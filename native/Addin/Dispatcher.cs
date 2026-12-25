using System.Collections.Concurrent;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

// Revit owns the UI thread. Never block it waiting for a pipe or for a task.
internal sealed class Dispatcher : IExternalEventHandler, IDisposable
{
    private readonly Dictionary<string, ToolSpec> tools = ModelCatalog.Tools.Concat(ScriptCatalog.Tools)
        .Concat(BimCatalog.Entries.Values.Select(e => e.Tool)).Append(BimCatalog.AutomaticCommit)
        .Append(HouseCatalog.Host).Append(HouseCatalog.MatchHost).Append(HouseCatalog.Sample).ToDictionary(t => t.Name);
    private readonly Dictionary<string, BimSession> sessions = [];
    private readonly ConcurrentQueue<string> departures = new();
    private const int TurnMs = 100;
    private readonly RevitQueue queue;
    private readonly RevitJobs jobs;
    private readonly ScriptRunner scripts = new(beginJournal: BeginJournal);
    private static PrepareReceipt BeginJournal(Document doc)
    {
        var before = ModelTools.CaptureWarnings(doc);
        return (op, previewToken, edits, receiptId, approval) =>
        {
            var after = ModelTools.CaptureWarnings(doc);
            return rev => ModelTools.RecordCommit(doc, op, previewToken, rev,
                edits.Created, edits.Changed, edits.Deleted, before, after, receiptId, approval: approval);
        };
    }
    private readonly ExternalEvent wake;
    private readonly Dictionary<Document, long> revisions = [];
    private readonly Dictionary<Document, int> undone = [];
    private readonly Dictionary<int, Document> closing = [];
    private bool closed;
    private volatile bool paused;
    private int revocations; // UI thread only.
    internal bool Paused => paused;
    internal SessionActivity Activity { get; } = new();
    internal string? TrustedSession => scripts.TrustedSession;

    internal Dispatcher()
    {
        queue = new(reviewing: () => Activity.AwaitingReview);
        jobs = new(Activity.Phase);
        wake = ExternalEvent.Create(this);
    }
    public string GetName() => "RevitMCP";

    private void Advance(Document doc) => revisions[doc] = revisions.GetValueOrDefault(doc) + 1;

    internal void Changed(object? sender, DocumentChangedEventArgs e)
    {
        var doc = e.GetDocument();
        if (doc == null || !doc.IsValidObject) return;
        // An inner commit can erase Redo even when its group rolls back.
        if (e.Operation == UndoOperation.TransactionCommitted) undone.Remove(doc);
        if (EditGroup.Holds(doc)) return;
        Advance(doc);
        if (e.Operation is UndoOperation.TransactionUndone or UndoOperation.TransactionRedone)
        {
            var names = e.GetTransactionNames();
            int count = Math.Max(1, names.Count);
            bool redo = e.Operation == UndoOperation.TransactionRedone;
            int remaining = undone.GetValueOrDefault(doc) + (redo ? -count : count);
            if (remaining > 0) undone[doc] = remaining;
            else undone.Remove(doc);
            ModelTools.Journal.ObserveUndo(ModelTools.DocumentId(doc), names, redo);
        }
    }

    internal void Closing(object? sender, DocumentClosingEventArgs e)
    {
        if (e.Document == null) return;
        // The close can be cancelled, or trigger a later Save. Revoke
        // permissions now but keep the journal until the document is gone.
        closing[e.DocumentId] = e.Document;
        foreach (var (id, session) in sessions)
            if (session.Document.IsValidObject && session.Document.Equals(e.Document))
            {
                scripts.Disconnect(id);
                session.Revoke();
            }
    }

    internal void SavedAs(Document doc)
    {
        // Record each change, even A -> B -> A between client calls.
        string current = ModelTools.DocumentId(doc);
        foreach (var (id, session) in sessions)
            if (session.Document.IsValidObject && session.Document.Equals(doc) && session.BoundId != current)
            {
                scripts.Disconnect(id);
                session.Revoke();
                session.ReadProject = false;
            }
    }

    internal void Closed(object? sender, DocumentClosedEventArgs e)
    {
        if (!closing.Remove(e.DocumentId, out var doc) || e.Status != RevitAPIEventStatus.Succeeded) return;
        PruneRevisions(doc);
        ModelTools.ReleaseDocumentId(doc);
    }

    private long Revision(Document? doc)
    {
        if (doc == null || !doc.IsValidObject) return 0;
        PruneRevisions();
        return revisions.GetValueOrDefault(doc);
    }

    private void PruneRevisions(Document? closedDocument = null)
    {
        if (closedDocument == null && revisions.Count <= 8) return;
        ModelTools.DropClosed(revisions, closedDocument);
        ModelTools.DropClosed(undone, closedDocument);
    }

    internal void Revoke()
    {
        revocations++;
        scripts.Revoke();
        foreach (var session in sessions.Values) session.Revoke();
    }

    // Only Revit's session controls can change this state. Cancel work that
    // has not started, and require a fresh preview even after a quick resume.
    internal void SetPaused(bool value)
    {
        lock (queue)
        {
            paused = value;
            if (value) queue.RejectPending();
        }
        if (value)
        {
            Revoke();
            foreach (var session in sessions.Values) session.ReadProject = false;
        }
    }

    internal Task<byte[]> Dispatch(Request request, string session, CancellationToken token)
    {
        try
        {
            if (request.Name == BimCatalog.AutomaticCommit.Name || request.Arguments.TryGetProperty("auto_document_id", out _))
                Activity.MarkAutomatic(session);
            if (request.Name == BimCatalog.Job.Name)
                return Task.FromResult(jobs.Control(session, request.Arguments));
            if (request.Name == "get_revit_diagnostics" && request.Arguments.TryGetProperty("activity_only", out var only)
                && only.ValueKind == JsonValueKind.True)
            {
                tools[request.Name].Validate(request.Arguments);
                return Task.FromResult(Activity.Report(session, request.Arguments, paused));
            }
            if (paused) return Task.FromResult(RevitQueue.Paused);
            if (jobs.ActiveId(session) is { } running)
                return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    is_error = true, status = "not_started", reason = "busy", active_job_id = running,
                    error = "Another job is still running on this connection. Use active_job_id as the job_id for revit_job. This request was not queued."
                }));
            if (!tools.TryGetValue(request.Name, out var tool))
                return Error("Unknown Revit tool.");
            tool.Validate(request.Arguments);
            return request.DeferAfterSeconds > 0
                ? jobs.Run(session, request.DeferAfterSeconds, token, cancel => Submit(request, session, cancel), request.ReplyTimeout)
                : Submit(request, session, token);
        }
        catch (Exception ex) { return Error(ex.Message); }
    }

    private Task<byte[]> Submit(Request request, string session, CancellationToken token)
    {
        bool compile = ScriptRunner.IsCheck(request.Name, request.Arguments);
        lock (queue)
        {
            if (paused) return Task.FromResult(RevitQueue.Paused);
            if (closed || token.IsCancellationRequested) return NotStarted(RevitQueue.Busy);
            if (!compile && wake.Raise() is not (ExternalEventRequest.Accepted or ExternalEventRequest.Pending))
                return NotStarted(RevitQueue.Busy);
            return Activity.Measure(session, compile ? "check_c#" : request.Name, compile, () =>
                compile ? Task.Run(() =>
            {
                try { return JsonSerializer.SerializeToUtf8Bytes(ScriptRunner.Check(request.Arguments, token)); }
                catch (Exception e) { return JsonSerializer.SerializeToUtf8Bytes(Protocol.Error(e.Message)); }
            }, token) : queue.Enqueue(request, session, token));
        }
    }

    private static Task<byte[]> Error(string message) =>
        Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(Protocol.Error(message)));

    private static Task<byte[]> NotStarted(string message) => Task.FromResult(RevitQueue.NotStarted(message, "busy"));

    internal void Disconnect(string id)
    {
        Activity.Disconnected(id);
        jobs.Disconnect(id);
        lock (queue)
        {
            if (closed) return;
            departures.Enqueue(id);
            try { wake.Raise(); }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { } // Closing Revit.
        }
    }

    // Take turns with Revit. Several clients can keep this queue filled forever,
    // and until Execute returns nobody can press Pause or use the project.
    private void Wake()
    {
        lock (queue)
        {
            if (closed || !queue.Any) return;
            try
            {
                if (wake.Raise() is ExternalEventRequest.Accepted or ExternalEventRequest.Pending) return;
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { return; } // Closing Revit.
        }
        // Revit refused, and nobody else may call. Queued work expires, so this ends.
        _ = Task.Delay(TurnMs).ContinueWith(_ => Wake(), TaskScheduler.Default);
    }

    public void Execute(UIApplication app)
    {
        long turn = Environment.TickCount64;
        while (true)
        {
            RevitQueue.Work? item;
            lock (queue)
            {
                while (departures.TryDequeue(out var id))
                {
                    scripts.Disconnect(id);
                    if (sessions.Remove(id, out var departed)) departed.Dispose();
                }
                if (Environment.TickCount64 - turn >= TurnMs && queue.Any)
                {
                    // Background runs behind clicks and painting, and after this handler
                    // has returned, so it does not depend on raising from inside it.
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Background, Wake);
                    return;
                }
                item = queue.Take();
                if (item == null) return;
            }
            int before = revocations;
            var previous = EditGroup.Context;
            try
            {
                Activity.Start(item.Session);
                item.Client.ThrowIfCancellationRequested();
                var result = Dispatch(app, item);
                // Only plain data leaves the API context. Detached snapshots
                // prevent Revit objects from being accessed on a pipe thread.
                item.Reply.TrySetResult(result as byte[] ?? JsonSerializer.SerializeToUtf8Bytes(result));
            }
            catch (RedoPendingException e) { item.Reply.TrySetResult(RevitQueue.NotStarted(e.Message, "redo_pending")); }
            catch (InvalidPreviewException e) { item.Reply.TrySetResult(RevitQueue.NotStarted(e.Message, e.Reason)); }
            catch (ReviewEnded e) { item.Reply.TrySetResult(RevitQueue.NotStarted(e.Message, e.Reason)); }
            catch (UnconfirmedEditException e)
            {
                item.Reply.TrySetResult(JsonSerializer.SerializeToUtf8Bytes(
                    new { is_error = true, transaction = "Unknown", reason = "outcome_unknown", error = e.Message }));
            }
            catch (RolledBackException e)
            {
                item.Reply.TrySetResult(JsonSerializer.SerializeToUtf8Bytes(
                    new { is_error = true, transaction = "RolledBack", reason = e.Reason, error = e.Message }));
            }
            catch (OperationCanceledException) when (item.Client.IsCancellationRequested)
            {
                item.Reply.TrySetResult(JsonSerializer.SerializeToUtf8Bytes(new { is_error = true, reason = "cancelled", error = "This request was cancelled." }));
            }
            catch (Exception e)
            {
                item.Reply.TrySetResult(JsonSerializer.SerializeToUtf8Bytes(Protocol.Error(e.Message)));
            }
            finally
            {
                EditGroup.Context = previous;
                SessionActivity.End();
                // Revit or a script can pump messages, so Pause or End trust can arrive
                // during the call. Its new preview or grant was stored after that.
                if (revocations != before) Discard(item.Session);
            }
        }
    }

    private void Discard(string id)
    {
        scripts.Disconnect(id);
        if (!sessions.TryGetValue(id, out var session)) return;
        session.Revoke();
        if (paused) session.ReadProject = false;
    }

    private object Dispatch(UIApplication app, RevitQueue.Work item)
    {
        var (request, id, token) = item;
        var doc = app.ActiveUIDocument?.Document;
        bool commit = request.Name == BimCatalog.AutomaticCommit.Name || request.Name == "commit_bim_edit" ||
            request.Name is "execute_revit_code" or "build_house" &&
            request.Arguments.TryGetProperty("mode", out var commitMode) && commitMode.ValueEquals("commit");
        bool projectChanged = false;
        string? previousId = null, previousTitle = null;
        if (sessions.TryGetValue(id, out var last) &&
            (doc == null || !last.Document.IsValidObject || !last.Document.Equals(doc) || last.BoundId != ModelTools.DocumentId(doc)))
        {
            scripts.Disconnect(id);
            if (request.Name != "get_revit_project_info" || request.ImplicitProjectRead)
            {
                string prior = last.Document.IsValidObject ? $"'{last.BoundTitle}'" : "a closed project";
                string current = doc == null ? "no document" : $"'{doc.Title}'";
                if (commit)
                    throw new InvalidPreviewException("document_changed",
                        $"Active document changed from {prior} to {current}. Confirm the original project with get_revit_project_info.");
                throw new InvalidOperationException($"Active document changed from {prior} to {current}. Previous IDs, handles and previews do not apply. Call get_revit_project_info and find the targets again.");
            }
            projectChanged = true;
            previousId = last.BoundId;
            previousTitle = last.BoundTitle;
            last.Dispose();
            sessions.Remove(id);
            last = null;
        }
        bool protect = doc != null && undone.ContainsKey(doc);
        if (protect)
        {
            bool preview = request.Name is "execute_revit_code" or "build_house"
                ? !request.Arguments.TryGetProperty("mode", out var mode) || !mode.ValueEquals("commit")
                : BimCatalog.Entries.TryGetValue(request.Name, out var op) && op.Action == BimAction.Preview;
            if (preview)
            {
                if (!request.Arguments.TryGetProperty("allow_clear_redo", out var allow) || !allow.GetBoolean())
                    return RevitQueue.NotStarted("A preview can clear Revit's Redo history, even if rolled back. " +
                        "Finish Redo in Revit first. Only if the user wants to discard Redo, preview with allow_clear_redo=true.", "redo_pending");
                protect = false;
            }
        }
        EditGroup.Context = (Advance, protect ? doc : null);
        if (request.Name == HouseCatalog.Sample.Name)
        {
            if (last?.ReadProject != true || doc == null || request.Arguments.GetProperty("document_id").GetString() != ModelTools.DocumentId(doc))
                throw new InvalidOperationException("Read the active project first. The sample requires its current document ID.");
            return HouseSample.Build(app, doc, token, BeginJournal(doc), () => Revision(doc));
        }
        if (doc != null && last == null) sessions[id] = last = new BimSession(doc) { Revision = () => Revision(doc) };
        if (request.Name == BimCatalog.AutomaticCommit.Name || BimCatalog.Writes(request.Name) ||
            request.Name is "execute_revit_code" or "build_house")
        {
            if (doc == null || last == null || !last.ReadProject)
            {
                const string readFirst = "Call get_revit_project_info on this connection before making changes.";
                if (commit) throw new InvalidPreviewException("project_check_required", readFirst);
                throw new InvalidOperationException(readFirst);
            }
            // A reply may have been lost. Check before consuming a different, newer preview.
            var args = request.Arguments;
            if (args.TryGetProperty("preview_token", out var key) && key.ValueKind == JsonValueKind.String &&
                (!args.TryGetProperty("document_id", out var target) || target.ValueEquals(ModelTools.DocumentId(doc))) &&
                ModelTools.Journal.Query(ModelTools.DocumentId(doc), key.GetString()).FirstOrDefault() is { } prior)
            {
                bool undone = prior.UndoOrder != 0;
                return new
                {
                    is_error = true, status = "not_started", reason = "already_committed",
                    prior_receipt_id = prior.ReceiptId, undo_observed = undone,
                    error = $"Already committed as receipt {prior.ReceiptId}" +
                        (undone ? ", then undone in Revit." : ".") +
                        " This request did not run. Do not repeat the edit. Check get_execution_journal with the preview_token and inspect the current model."
                };
            }
            if (request.Name is "execute_revit_code" or "build_house")
                return scripts.Run(app, request.Name, request.Arguments, id, last.Revision, token);
            return last.Execute(app, request, last.Revision, token);
        }
        if (request.Name == "get_revit_project_info" && !request.ImplicitProjectRead && last != null) last.ReadProject = true;
        if (request.Name == "match_house_types")
            return TypeMatch.Find(doc ?? throw new InvalidOperationException("Open a project first."),
                PlanReader.Inspect(request.Arguments.GetProperty("plan")).Plan,
                request.Arguments.TryGetProperty("material_query", out var query) ? query.GetString() : null);
        var reply = ModelTools.Run(app, request.Name, request.Arguments, token, last);
        return projectChanged ? Protocol.ProjectChanged(JsonSerializer.SerializeToElement(reply), previousId, previousTitle) : reply;
    }

    public void Dispose()
    {
        lock (queue)
        {
            closed = true;
            queue.CancelPending();
            wake.Dispose();
        }
        jobs.Dispose();
        scripts.Revoke();
        foreach (var session in sessions.Values) session.Dispose();
        sessions.Clear();
        revisions.Clear();
        undone.Clear();
    }
}
