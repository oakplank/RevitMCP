using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

// Finalize the warning comparison before assimilation. Only the receipt write
// should remain after Revit has made an edit permanent.
internal delegate Action<long> PrepareReceipt(string operation, string? token, ScriptEdits edits, string receiptId, string approval);

// All entry points run on Revit's UI thread. A pipe gets one outstanding
// preview. Its token does not grant permission to execute anything.
internal sealed class ScriptRunner(TimeProvider? clock = null,
    Func<Document, PrepareReceipt>? beginJournal = null)
{
    private sealed record Grant(string Session, Document Document, long Issued);
    private sealed record Preview(string Token, string Tool, string? Code, byte[]? Assembly, HousePlan? Plan,
        Document Document, long ViewId, WorkingView.Pick[] Selection, long Revision, long Issued, ScriptImages Images, ScriptEdits Edits);

    private readonly Dictionary<string, Preview> previews = new();
    private readonly TimeProvider timer = clock ?? TimeProvider.System;
    private Grant? grant;
    private static readonly Lazy<Func<string, CancellationToken, byte[]>> Compile = new(() =>
    {
        string db = typeof(Document).Assembly.Location, ui = typeof(UIApplication).Assembly.Location;
#if REVIT2025
        return new CompilerContext().Create(db, ui);
#else
        return new ScriptCompiler(db, ui).Compile;
#endif
    });

    internal static bool IsCheck(string name, JsonElement args) => name == "execute_revit_code" &&
        args.TryGetProperty("mode", out var mode) && mode.ValueEquals("check");

    // Does not access a document, load emitted code, issue a preview token,
    // or read or change a grant. Safe to run off the Revit API thread.
    internal static object Check(JsonElement args, CancellationToken token)
    {
        if (!IsCheck("execute_revit_code", args) || args.EnumerateObject().Any(p => p.Name is not ("mode" or "code")) ||
            !args.TryGetProperty("code", out var body) || string.IsNullOrWhiteSpace(body.GetString()))
            throw new ArgumentException("For mode=check supply code alone. Nothing ran.");
        var source = body.GetString()!;
        CheckText(source);
        _ = Compile.Value(source, token);
        return new
        {
            status = "success", mode = "check", compiled = true, executed = false,
            revit_year = Target.Year, source_sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))
        };
    }

    internal string? TrustedSession => grant is { } value && timer.GetElapsedTime(value.Issued) < TimeSpan.FromMinutes(30)
        ? value.Session : null;
    internal bool HasTrust => TrustedSession != null && grant!.Document.IsValidObject;
    private bool Expired(Preview preview) => timer.GetElapsedTime(preview.Issued) >= TimeSpan.FromMinutes(10);

    internal void Revoke()
    {
        grant = null;
        previews.Clear();
    }

    internal void Disconnect(string sessionId)
    {
        if (grant?.Session == sessionId) grant = null;
        previews.Remove(sessionId);
    }

    internal byte[] Run(UIApplication app, string name, JsonElement args, string sessionId, Func<long> revision,
        CancellationToken cancellation)
    {
        bool house = name == "build_house";
        if ((!house && name != "execute_revit_code") || string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Expected a connected model edit request.");
        cancellation.ThrowIfCancellationRequested();
        if (IsCheck(name, args)) return JsonSerializer.SerializeToUtf8Bytes(Check(args, cancellation));
        var ui = app.ActiveUIDocument ?? throw new InvalidOperationException("Open a Revit document.");
        var doc = ui.Document;
        var view = WorkingView.Require(ui);
        if (doc.IsReadOnly || doc.IsModifiable)
            throw new InvalidOperationException("Open a writable document and finish the current transaction.");

        bool commit = args.TryGetProperty("mode", out var mode) && mode.GetString() == "commit";
        bool automatic = args.TryGetProperty("auto_document_id", out var target);
        if (automatic && (!house || !commit))
            throw new ArgumentException("Only a typed house commit supports automatic building.");
        string? source = args.TryGetProperty("code", out var body) ? body.GetString() : null;
        string? token = args.TryGetProperty("preview_token", out var key) ? key.GetString() : null;
        // A malformed call runs nothing. Reject it before it can spend a reviewed preview.
        bool hasPlan = args.TryGetProperty("plan", out var data);
        if (!commit && token != null) throw new ArgumentException("Use preview_token only with mode=commit.");
        if (commit && args.EnumerateObject().Any(p => p.Name is "capture" or "pixel_size" or "focus_ids" or "allow_clear_redo"))
            throw new ArgumentException("Commit uses the exact preview capture. Send only mode and preview_token.");
        if (!house && args.TryGetProperty("capture", out var capture) && capture.ValueEquals("target") && args.TryGetProperty("focus_ids", out _))
            throw new ArgumentException("For capture=target omit focus_ids and return a view_id from the script.");
        if (house && (args.TryGetProperty("code", out _) || commit == hasPlan))
            throw new ArgumentException("Supply plan for preview. For commit supply the preview token without a plan.");
        if (!house && !commit && (string.IsNullOrWhiteSpace(source) || source.Length > 32000))
            throw new ArgumentException("Provide 1 to 32000 characters of C# code for preview.");
        string documentId = ModelTools.DocumentId(doc);
        long viewId = view.Id.Value;
        var selection = WorkingView.Selection(ui);
        long startRevision = revision();
        if (commit && previews.TryGetValue(sessionId, out var pending) && pending.Token != token)
            throw new InvalidPreviewException("token_mismatch", "This token does not match the last preview. This request did not replace that preview.");
        previews.Remove(sessionId, out var saved);
        if (commit)
        {
            if (saved == null)
                throw new InvalidPreviewException("no_pending_preview", "Missing or stale preview. Only one C# or house preview is kept per connection.");
            if (saved.Tool != name || saved.Token != token || (source != null && source != saved.Code))
                throw new InvalidPreviewException("token_mismatch", "Mismatched or stale preview. Commit the reviewed operation with its exact token.");
            if (!saved.Document.IsValidObject || !saved.Document.Equals(doc))
                throw new InvalidPreviewException("document_changed", "The preview is stale. The active document changed.");
            if (saved.ViewId != viewId)
                throw new InvalidPreviewException("view_changed", "The preview is stale. The active view changed.");
            if (!saved.Selection.SequenceEqual(selection))
                throw new InvalidPreviewException("selection_changed", "The preview is stale. The selection changed.");
            if (saved.Revision != startRevision)
                throw new InvalidPreviewException("model_changed", "The preview is stale. The model changed.");
            if (Expired(saved))
                throw new InvalidPreviewException("expired", "The preview is stale. Its ten minutes elapsed.");
            source = saved.Code;
        }
        else saved = null;
        var images = ScriptImages.Read(args, saved?.Images, house ? "both" : "none");
        string document = string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName;
        long Deadline() => saved == null ? long.MaxValue :
            Environment.TickCount64 + 600_000 - (long)timer.GetElapsedTime(saved.Issued).TotalMilliseconds;
        bool trusted = false, grantTrust = false;
        byte[]? assembly = null;
        HousePlan? plan = null;
        if (house)
        {
            // Only this fixed operation can preview without a popup. Never accept
            // a code body on this path or apply a script trust grant to a house.
            plan = saved?.Plan ?? PlanReader.Read(data);
            if (commit)
            {
                var unverified = plan.Fixtures.FirstOrDefault(f => f.Representation == "family" && f.FrontOffset == null);
                if (unverified != null)
                    throw new InvalidOperationException($"Check the front of '{unverified.Id}' in plan. Supply front_offset_degrees and preview again.");
                var details = plan.ToReviewText();
                CheckText(details);
                if (automatic)
                {
                    if (!target.ValueEquals(documentId))
                        throw new InvalidOperationException("The automatic build is bound to a different document.");
                    HouseSample.RequireEmptyGround(app, doc);
                }
                else
                    ScriptReview.Ask(app.MainWindowHandle, document, view.Name, details, saved!.Edits.Summary,
                        images.Mode, cancellation, house: true, expiresAt: Deadline());
            }
        }
        else
        {
            CheckText(source!);
            // Compile first, as mode=check does. Do not ask a person to read code that cannot
            // run. A commit uses the actual bytes previewed, with fresh script state.
            assembly = saved?.Assembly ?? Compile.Value(source!, cancellation);
            trusted = HasTrust && grant!.Session == sessionId && grant.Document.Equals(doc);
            grantTrust = !trusted && ScriptReview.Ask(app.MainWindowHandle, document, view.Name, source!,
                saved?.Edits.Summary, images.Mode, cancellation, expiresAt: Deadline());
            cancellation.ThrowIfCancellationRequested();
        }
        void CheckContext(long[]? deleted = null, string message = "The document, view or selection changed. Preview again.")
        {
            var current = app.ActiveUIDocument;
            // Revit drops deleted elements from the selection. Typed edits compare it the same way.
            if (!doc.IsValidObject || current == null || !doc.Equals(current.Document) || documentId != ModelTools.DocumentId(doc)
                || WorkingView.Current(current)?.Id.Value != viewId
                || !WorkingView.SameSelection(current, selection, deleted))
                throw new InvalidOperationException(message);
        }
        if (commit)
        {
            var current = app.ActiveUIDocument;
            if (!doc.IsValidObject || current == null || !doc.Equals(current.Document) || documentId != ModelTools.DocumentId(doc))
                throw new InvalidPreviewException("document_changed", "The active document changed during review.");
            if (WorkingView.Current(current)?.Id.Value != viewId)
                throw new InvalidPreviewException("view_changed", "The active view changed during review.");
            if (!WorkingView.SameSelection(current, selection, null))
                throw new InvalidPreviewException("selection_changed", "The selection changed during review.");
            if (revision() != startRevision)
                throw new InvalidPreviewException("model_changed", "The model changed during review.");
            if (Expired(saved!) || (trusted && !HasTrust))
                throw new InvalidPreviewException("expired", "The preview or approval expired.");
        }
        else
        {
            CheckContext();
            if (revision() != startRevision || (trusted && !HasTrust))
                throw new InvalidOperationException("Model changed or approval expired. Preview again.");
        }
        cancellation.ThrowIfCancellationRequested();
        if (grantTrust) grant = new Grant(sessionId, doc, timer.GetTimestamp());

        // Reading the review must not use up the time the approved edit needs.
        var client = cancellation;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(client);
        budget.CancelAfter(TimeSpan.FromMinutes(3));
        cancellation = budget.Token;
        var edits = new ScriptEdits();
        string label = house ? "RevitMCP build house" : "RevitMCP script";
        var recordJournal = commit ? beginJournal?.Invoke(doc) : null;
        var receiptId = recordJournal == null ? null : Guid.NewGuid().ToString("N");
        using var group = new EditGroup(doc, label);
        try
        {
            JsonElement result = default;
            Func<object>? measure = null;
            edits.Apply(app, doc, label, () =>
            {
                if (house) measure = HouseBuilder.Prepare(app, plan!, cancellation, edits);
                else result = new ScriptContext().Run(assembly!, app, ui, doc, view, cancellation);
            }, cancellation);
            if (house && edits.Deleted.Length > 0)
                throw new InvalidOperationException("Building this house would delete existing elements. Check for conflicts.");
            if (house && edits.Created.Length == 0)
                throw new InvalidOperationException("Revit did not report any new house elements. Cannot verify this edit.");
            saved?.Edits.Verify(edits);
            cancellation.ThrowIfCancellationRequested();
            // A wall join can change at the inner commit. Measure the resulting
            // geometry while the group can still roll back the entire edit.
            if (house) result = JsonSerializer.SerializeToElement(measure!());
            cancellation.ThrowIfCancellationRequested();
            // Prefer the requested building elements over generated types, views and sketch curves.
            var focus = house && images.Mode != "none" && result.TryGetProperty("elements", out var items)
                ? items.EnumerateArray().Select(e => e.GetProperty("element_id").GetInt64()).ToArray()
                : edits.Created;
            var captures = images.Capture(app, doc, focus, result);
            // A read has no Undo item. A receipt for it could claim the next Undo.
            bool changed = edits.Created.Length + edits.Changed.Length + edits.Deleted.Length != 0;
            if (!commit && changed) token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            // Materialize and size the response while the model can still roll
            // back. Multiple large PNGs can exceed the combined transport limit.
            long issued = timer.GetTimestamp();
            string approval = house && !commit ? "typed_preview" : automatic ? "automatic_house" :
                trusted || grantTrust ? "trusted_session" : "once";
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                status = "success",
                mode = commit ? "commit" : "preview",
                transaction = commit ? "Committed" : "RolledBack",
                approval,
                preview_token = commit ? null : token,
                expires_at_utc = commit || token == null ? (DateTimeOffset?)null : timer.GetUtcNow().AddMinutes(10),
                commit_blocked = changed ? null : "No element changes recorded. There is nothing to commit.",
                receipt_id = receiptId,
                result, captures,
                created_ids = edits.Created.Take(500).ToArray(), created_count = edits.Created.Length, created_ids_truncated = edits.Created.Length > 500,
                changed_ids = edits.Changed.Take(500).ToArray(), changed_count = edits.Changed.Length, changed_ids_truncated = edits.Changed.Length > 500,
                deleted_ids = edits.Deleted.Take(500).ToArray(), deleted_count = edits.Deleted.Length, deleted_ids_truncated = edits.Deleted.Length > 500
            });
            if (bytes.Length > Protocol.ReplyLimit)
                throw new ArgumentException("Response exceeds 24 MiB. Use a smaller pixel_size or fewer images.");
            cancellation.ThrowIfCancellationRequested();
            // Test before rollback as well, so a preview cannot pass a script that no commit would accept.
            CheckContext(edits.Deleted, commit ? "The document, view or selection changed. Preview again."
                : "This script changes the active view or selection, so it cannot be committed. Remove that and preview again.");
            if (commit)
            {
                cancellation.ThrowIfCancellationRequested();
                var record = recordJournal?.Invoke(name, saved?.Token, edits, receiptId!, approval);
                cancellation.ThrowIfCancellationRequested();
                group.Commit();
                try { record?.Invoke(revision()); }
                catch (Exception) { bytes = ScriptEdits.IncompleteReceipt(bytes); }
                if (automatic)
                {
                    try { HouseSample.Frame(ui, view, plan!); }
                    catch (Exception) { } // A framing failure cannot undo a completed build.
                }
            }
            else
            {
                group.RollBack();
                WorkingView.RestoreSelection(ui, selection);
                CheckContext();
                // The inner commit and group rollback can each raise DocumentChanged.
                // Bind to the revision AFTER both, including any temporary capture views.
                if (token != null)
                    previews[sessionId] = new Preview(token, name, source, assembly, plan, doc, viewId, selection, revision(),
                        issued, images, edits);
            }
            return bytes;
        }
        catch (Exception e) when (group.GetStatus() == TransactionStatus.Started)
        {
            group.RollBack();
            if (doc.IsValidObject && doc.Equals(app.ActiveUIDocument?.Document)) WorkingView.RestoreSelection(ui, selection);
            if (e is OperationCanceledException && cancellation.IsCancellationRequested)
            {
                if (!client.IsCancellationRequested)
                    throw new RolledBackException("Stopped at the three-minute limit. Nothing was kept. Split the edit into smaller steps.", e, "time_limit");
                throw new RolledBackException("Cancelled. Nothing was kept.", e);
            }
            throw new RolledBackException(e.Message, e);
        }
    }

    private static void CheckText(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is '\t' or '\n' or '\r') continue;
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                throw new ArgumentException("Remove hidden control or formatting characters from the request.");
        }
    }

}

internal sealed record ScriptImages(string Mode, long[]? Focus, int Size)
{
    internal static ScriptImages Read(JsonElement args, ScriptImages? previous, string defaultMode) => new(
        args.TryGetProperty("capture", out var mode) ? mode.GetString()! : previous?.Mode ?? defaultMode,
        args.TryGetProperty("focus_ids", out var ids) ? ids.EnumerateArray().Select(id => id.GetInt64()).ToArray() : previous?.Focus,
        args.TryGetProperty("pixel_size", out var size) ? size.GetInt32() : previous?.Size ?? 1200);

    internal object[] Capture(UIApplication app, Document doc, long[] created, JsonElement result)
    {
        if (Mode == "target")
        {
            if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("view_id", out var id) ||
                id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long viewId) || viewId <= 0)
                throw new ArgumentException("For capture=target return new { view_id = drawing.Id.Value }; from the script.");
            return ModelTools.CaptureTarget(doc, new ElementId(viewId), Size);
        }
        if (Mode == "none") return [];
        bool CanFrame(long id)
        {
            var element = doc.GetElement(new ElementId(id));
            if (element is null or ElementType or Level or View || element.Category?.CategoryType != CategoryType.Model)
                return false;
            using var bounds = element.get_BoundingBox(null);
            return bounds != null;
        }
        long[] focus = Focus ?? (created.Length <= 500 ? created.Where(CanFrame).ToArray() : []);
        return ModelTools.Capture(app, Mode, focus, Size);
    }
}
