using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal sealed class ScriptEdits : IFailuresPreprocessor
{
    internal long[] Created { get; private set; } = [];
    internal long[] Changed { get; private set; } = [];
    internal long[] Deleted { get; private set; } = [];
    internal string Summary => $"{Created.Length} created, {Changed.Length} modified and {Deleted.Length} deleted";
    private string? failure;
    // A Revit edit scope (e.g. native stairs) needs the outer group but no open transaction.
    internal Action? AfterCommit { get; set; }

    internal static void Expect(TransactionStatus actual, TransactionStatus expected)
    {
        if (actual != expected)
            throw new InvalidOperationException($"Expected {expected}. Revit returned {actual}. Check the model before retrying.");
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
        if (accessor.GetSeverity() == FailureSeverity.None) return FailureProcessingResult.Continue;
        failure = string.Join("\n", accessor.GetFailureMessages().OrderByDescending(m => m.GetSeverity()).Take(5)
            .Select(m => $"{m.GetSeverity()} {m.GetDescriptionText()} [{string.Join(", ", m.GetFailingElementIds().Take(10).Select(id => id.Value))}]"));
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
                if (failure != null) throw new InvalidOperationException($"Revit rejected the edits. {failure}");
                Expect(status, TransactionStatus.Committed);
                cancellation.ThrowIfCancellationRequested();
                AfterCommit?.Invoke();
                if (failure != null) throw new InvalidOperationException($"Revit rejected the edits. {failure}");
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
