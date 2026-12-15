using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

// All entry points run on Revit's UI thread. A pipe gets one outstanding
// preview. Its token does not grant permission to execute anything.
internal sealed class ScriptRunner(TimeProvider? clock = null)
{
    private sealed record Grant(string Session, Document Document, long Issued);
    private sealed record Preview(string Token, string Tool, string? Code, byte[]? Assembly, HousePlan? Plan,
        Document Document, long ViewId, long[] Selection, long Revision, long Issued, ScriptImages Images, ScriptEdits Edits);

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

    internal bool HasTrust => grant != null && timer.GetElapsedTime(grant.Issued) < TimeSpan.FromMinutes(30)
        && grant.Document.IsValidObject;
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

    internal object Run(UIApplication app, string name, JsonElement args, string sessionId, Func<long> revision,
        CancellationToken cancellation)
    {
        bool house = name == "build_house";
        if ((!house && name != "execute_revit_code") || string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Expected a connected model edit request.");
        cancellation.ThrowIfCancellationRequested();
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
        long viewId = view.Id.Value;
        long[] selection = SelectedIds(ui);
        long startRevision = revision();
        previews.Remove(sessionId, out var saved);
        if (commit)
        {
            if (saved == null || saved.Tool != name || saved.Token != token || (source != null && source != saved.Code)
                || !saved.Document.IsValidObject || !saved.Document.Equals(doc) || saved.ViewId != viewId
                || saved.Revision != startRevision || !saved.Selection.SequenceEqual(selection)
                || Expired(saved))
                throw new InvalidOperationException("Missing, stale or mismatched preview. Preview the edit again.");
            source = saved.Code;
        }
        else
        {
            saved = null;
            if (token != null) throw new ArgumentException("Use preview_token only with mode=commit.");
        }

        var images = ScriptImages.Read(args, saved?.Images, house ? "both" : "none");
        string document = string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName;
        bool trusted = false, grantTrust = false;
        byte[]? assembly = null;
        HousePlan? plan = null;
        if (house)
        {
            // Only this fixed operation can preview without a popup. Never accept
            // a code body on this path or apply a script trust grant to a house.
            bool hasPlan = args.TryGetProperty("plan", out var data);
            if (args.TryGetProperty("code", out _) || commit == hasPlan)
                throw new ArgumentException("Supply plan for preview. For commit supply the preview token without a plan.");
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
                    if (!target.ValueEquals(ModelTools.DocumentId(doc)))
                        throw new InvalidOperationException("The automatic build is bound to a different document.");
                    HouseSample.RequireEmptyGround(app, doc);
                }
                else
                    ScriptReview.Ask(app.MainWindowHandle, document, view.Name, details, saved!.Edits.Summary,
                        images.Mode, cancellation, house: true);
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(source) || source.Length > 32000)
                throw new ArgumentException("Provide 1 to 32000 characters of C# code for preview.");
            CheckText(source);
            trusted = HasTrust && grant!.Session == sessionId && grant.Document.Equals(doc);
            grantTrust = !trusted && ScriptReview.Ask(app.MainWindowHandle, document, view.Name, source,
                saved?.Edits.Summary, images.Mode, cancellation);
            cancellation.ThrowIfCancellationRequested();
            // A commit uses the actual bytes previewed, with fresh script state.
            assembly = saved?.Assembly ?? Compile.Value(source, cancellation);
        }
        void CheckContext()
        {
            var current = app.ActiveUIDocument;
            if (!doc.IsValidObject || current == null || !doc.Equals(current.Document)
                || WorkingView.Current(current)?.Id.Value != viewId || !selection.SequenceEqual(SelectedIds(current)))
                throw new InvalidOperationException("The document, view or selection changed. Preview again.");
        }
        CheckContext();
        if (revision() != startRevision || (saved != null && Expired(saved))
            || (trusted && !HasTrust))
            throw new InvalidOperationException("Model changed or approval expired. Preview again.");
        cancellation.ThrowIfCancellationRequested();
        if (grantTrust) grant = new Grant(sessionId, doc, timer.GetTimestamp());

        var edits = new ScriptEdits();
        string label = house ? "RevitMCP build house" : "RevitMCP script";
        using var group = new TransactionGroup(doc, label);
        ScriptEdits.Expect(group.Start(), TransactionStatus.Started);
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
            var captures = images.Capture(app, doc, focus);
            cancellation.ThrowIfCancellationRequested();
            if (commit)
            {
                CheckContext();
                cancellation.ThrowIfCancellationRequested();
                ScriptEdits.Expect(group.Assimilate(), TransactionStatus.Committed);
                if (automatic) HouseSample.Frame(ui, view, plan!);
            }
            else
            {
                ScriptEdits.Expect(group.RollBack(), TransactionStatus.RolledBack);
                CheckContext();
                // The inner commit and group rollback can each raise DocumentChanged.
                // Bind to the revision AFTER both, including any temporary capture views.
                token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                previews[sessionId] = new Preview(token, name, source, assembly, plan, doc, viewId, selection, revision(),
                    timer.GetTimestamp(), images, edits);
            }
            return new
            {
                status = "success",
                mode = commit ? "commit" : "preview",
                transaction = commit ? "Committed" : "RolledBack",
                approval = house && !commit ? "typed_preview" : automatic ? "automatic_house" :
                    trusted || grantTrust ? "trusted_session" : "once",
                preview_token = commit ? null : token,
                result, captures,
                created_ids = edits.Created.Take(500).ToArray(), created_count = edits.Created.Length,
                changed_ids = edits.Changed.Take(500).ToArray(), changed_count = edits.Changed.Length,
                deleted_ids = edits.Deleted.Take(500).ToArray(), deleted_count = edits.Deleted.Length
            };
        }
        finally
        {
            if (group.GetStatus() == TransactionStatus.Started)
                ScriptEdits.Expect(group.RollBack(), TransactionStatus.RolledBack);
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

    private static long[] SelectedIds(UIDocument ui) => ui.Selection.GetElementIds().Select(id => id.Value).Order().ToArray();
}

internal sealed record ScriptImages(string Mode, long[]? Focus, int Size)
{
    internal static ScriptImages Read(JsonElement args, ScriptImages? previous, string defaultMode) => new(
        args.TryGetProperty("capture", out var mode) ? mode.GetString()! : previous?.Mode ?? defaultMode,
        args.TryGetProperty("focus_ids", out var ids) ? ids.EnumerateArray().Select(id => id.GetInt64()).ToArray() : previous?.Focus,
        args.TryGetProperty("pixel_size", out var size) ? size.GetInt32() : previous?.Size ?? 1200);

    internal object[] Capture(UIApplication app, Document doc, long[] created)
    {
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
