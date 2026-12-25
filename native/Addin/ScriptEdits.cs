using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal sealed class InvalidPreviewException(string reason, string detail)
    : InvalidOperationException(detail + " This request did not run. Check get_execution_journal by preview_token and inspect the model before repeating any edit." +
        (reason is "document_changed" or "project_check_required" or "no_pending_preview" ? " An empty journal cannot rule out an earlier commit." : ""))
{
    internal string Reason { get; } = reason;
}

// A failure at transaction commit can apply to several workflow steps.
internal sealed class RevitEditFailure(string message, bool warning) : InvalidOperationException(message)
{
    internal string Reason { get; } = warning ? "revit_warning" : "revit_error";
}

// Revit confirmed the rollback, so a reply can state the outcome.
internal sealed class RolledBackException(string message, Exception cause, string? reason = null) : Exception(message, cause)
{
    internal string? Reason { get; } = reason ?? (cause switch
    {
        OperationCanceledException => "cancelled",
        RevitEditFailure failure => failure.Reason,
        _ => null
    });
}

// A failed call can leave an edit in place when Revit cannot confirm rollback.
internal sealed class UnconfirmedEditException(Exception cause)
    : Exception($"Revit did not confirm the transaction outcome. {cause.Message} Inspect the model and do not repeat the edit.", cause);

internal sealed class RedoPendingException() : Exception(
    "Revit can still redo an edit. This read needs a temporary transaction that can clear Redo. " +
    "Use ordinary parameter reads or capture_revit_view on an existing view without focus_ids.");

// Revit reports inner commits even inside a preview. Count the outermost
// result once, including work that has no element IDs. Only a confirmed
// rollback can keep images and previews valid. Revit runs this on its UI thread.
internal sealed class EditGroup : IDisposable
{
    [ThreadStatic] private static EditGroup? active;
    [ThreadStatic] internal static (Action<Document>? Invalidate, Document? ProtectRedo) Context;
    private readonly EditGroup? parent = active;
    private readonly Document document;
    private readonly TransactionGroup group;
    private TransactionStatus state = TransactionStatus.Started;

    internal EditGroup(Document doc, string label, bool commitsInside = true)
    {
        if (commitsInside && doc.Equals(Context.ProtectRedo)) throw new RedoPendingException();
        document = doc;
        group = new TransactionGroup(doc, label);
        try { ScriptEdits.Expect(group.Start(), TransactionStatus.Started); }
        catch { group.Dispose(); throw; }
        active = this;
    }

    internal static bool Holds(Document doc) => active != null && active.document.Equals(doc);
    internal TransactionStatus GetStatus() => state;
    internal void RollBack() => Complete(TransactionStatus.RolledBack);
    internal void Commit() => Complete(TransactionStatus.Committed);

    private void Complete(TransactionStatus expected)
    {
        bool commit = expected == TransactionStatus.Committed;
        try
        {
            ScriptEdits.Expect(commit ? group.Assimilate() : group.RollBack(), expected);
            state = expected;
        }
        catch (Exception e)
        {
            // If assimilation failed with the group still open, the caller
            // can roll it back. Never infer a rollback just from an exception.
            state = TransactionStatus.Error;
            try { state = group.GetStatus(); }
            catch (Exception) { }
            if (!commit && state == TransactionStatus.Started)
            {
                // Only try to close a group that Revit still reports as open.
                // Never repeat the edit or its commit.
                try { state = group.RollBack(); }
                catch (Exception) { state = TransactionStatus.Error; }
            }
            if (state == TransactionStatus.RolledBack)
            {
                Finish();
                throw new RolledBackException(e.Message, e);
            }
            if (commit && state == TransactionStatus.Started) throw;
            state = TransactionStatus.Error;
            throw new UnconfirmedEditException(e);
        }
        Finish();
    }

    private void Finish()
    {
        if (active != this) return;
        active = parent;
        if (state != TransactionStatus.RolledBack && !Holds(document)) Context.Invalidate?.Invoke(document);
    }

    public void Dispose()
    {
        try
        {
            // A failed inner transaction can skip the explicit group rollback.
            if (state == TransactionStatus.Started) RollBack();
        }
        finally
        {
            try { group.Dispose(); }
            catch (Exception) when (active != this) { } // Preserve a confirmed outcome.
            catch (Exception e) { throw new UnconfirmedEditException(e); }
            finally { Finish(); }
        }
    }
}

internal sealed class ScriptEdits : IFailuresPreprocessor
{
    internal long[] Created { get; private set; } = [];
    internal long[] Changed { get; private set; } = [];
    internal long[] Deleted { get; private set; } = [];
    internal string Summary => $"{Created.Length} created, {Changed.Length} modified and {Deleted.Length} deleted";
    private RevitEditFailure? failure;
    internal Func<long, string>? RelatedSteps { get; set; }
    // A Revit edit scope (e.g. native stairs) needs the outer group but no open transaction.
    internal Action? AfterCommit { get; set; }

    internal static void Expect(TransactionStatus actual, TransactionStatus expected)
    {
        if (actual != expected)
            throw new InvalidOperationException($"Expected {expected}. Revit returned {actual}.");
    }

    // The transaction has already succeeded. Never turn a logging failure
    // into a failed tool call that could cause a client to run the edit twice.
    internal static byte[] IncompleteReceipt(byte[] committed)
    {
        try
        {
            var reply = System.Text.Json.Nodes.JsonNode.Parse(committed)!.AsObject();
            reply["journal_warning"] = "Committed. The receipt may be incomplete. Inspect the model and do not repeat this edit.";
            var annotated = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(reply);
            return annotated.Length <= Protocol.ReplyLimit ? annotated : committed;
        }
        catch (Exception) { return committed; }
    }

    internal void Verify(ScriptEdits current)
    {
        // Revit may assign new IDs to additions when rerunning a preview.
        if (Created.Length != current.Created.Length || !Changed.SequenceEqual(current.Changed)
            || !Deleted.SequenceEqual(current.Deleted))
            throw new InvalidOperationException("The number of additions or IDs of modified or deleted elements changed. Preview again.");
    }

    public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
    {
        // A warning can open a modal dialog and stall an unattended client.
        // Abort and report it with the affected IDs. Never discard warnings.
        var severity = accessor.GetSeverity();
        if (severity == FailureSeverity.None) return FailureProcessingResult.Continue;
        bool warning = severity == FailureSeverity.Warning;
        string summary = warning ? "Stopped on a Revit warning." : "Stopped on a Revit error.";
        try
        {
            // Read only while the accessor and any new elements are still valid.
            string Describe(ElementId id)
            {
                try
                {
                    var element = accessor.GetDocument().GetElement(id);
                    if (element == null) return id.Value.ToString();
                    string label = $"{element.Category?.Name ?? element.GetType().Name} {element.Name}".Trim();
                    if (label.Length > 96) label = label[..96];
                    return $"{id.Value} ({label}){RelatedSteps?.Invoke(id.Value)}";
                }
                catch (Exception) { return id.Value.ToString(); }
            }
            var messages = accessor.GetFailureMessages().OrderByDescending(m => m.GetSeverity()).Take(5).Select(m =>
            {
                var ids = m.GetFailingElementIds();
                string items = ids.Count == 0 ? "" : " [" + string.Join(", ", ids.Take(10).Select(Describe)) +
                    (ids.Count > 10 ? $", +{ids.Count - 10} more" : "") + "]";
                return m.GetDescriptionText() + items;
            });
            summary += " " + string.Join("\n", messages) + " IDs describe the attempted edit.";
        }
        catch (Exception) { } // A missing diagnostic must not allow a warning through.
        failure = new RevitEditFailure(summary, warning);
        return FailureProcessingResult.ProceedWithRollBack;
    }

    internal static void CheckWriteContext(Document doc)
    {
        using var probe = new Transaction(doc, "RevitMCP write check");
        Expect(probe.Start(), TransactionStatus.Started);
        Expect(probe.RollBack(), TransactionStatus.RolledBack);
    }

    internal void Apply(UIApplication app, Document doc, string label, Action edit,
        CancellationToken cancellation)
    {
        // Reading formatted schedule rows can leave Revit reporting the schedule
        // as modified by the next unrelated transaction. Clear pending read effects
        // before both passes. Never drop schedule IDs from the verified change set.
        cancellation.ThrowIfCancellationRequested();
        CheckWriteContext(doc);
        using var transaction = new Transaction(doc, label);
        Expect(transaction.Start(), TransactionStatus.Started);
        try
        {
            using var options = transaction.GetFailureHandlingOptions();
            options.SetForcedModalHandling(true).SetClearAfterRollback(true).SetFailuresPreprocessor(this);
            transaction.SetFailureHandlingOptions(options);
            edit();
            cancellation.ThrowIfCancellationRequested();

            // Include all model transactions in this action. A new stair can be
            // reported once when created and again when its run and rails are added.
            var added = new HashSet<long>();
            var changed = new HashSet<long>();
            var deleted = new HashSet<long>();
            void Track(object? sender, DocumentChangedEventArgs args)
            {
                if (!doc.Equals(args.GetDocument())) return;
                added.UnionWith(args.GetAddedElementIds().Select(id => id.Value));
                changed.UnionWith(args.GetModifiedElementIds().Select(id => id.Value));
                deleted.UnionWith(args.GetDeletedElementIds().Select(id => id.Value));
            }
            var application = app.Application;
            application.DocumentChanged += Track;
            try
            {
                var status = transaction.Commit();
                if (failure != null) throw failure;
                Expect(status, TransactionStatus.Committed);
                cancellation.ThrowIfCancellationRequested();
                AfterCommit?.Invoke();
                if (failure != null) throw failure;
            }
            finally { application.DocumentChanged -= Track; }
            Created = added.Except(deleted).Order().ToArray();
            Changed = changed.Except(added).Except(deleted).Order().ToArray();
            Deleted = deleted.Except(added).Order().ToArray();
        }
        finally
        {
            if (transaction.GetStatus() == TransactionStatus.Started)
                Expect(transaction.RollBack(), TransactionStatus.RolledBack);
        }
    }
}
