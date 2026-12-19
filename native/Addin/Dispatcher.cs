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
    private readonly RevitQueue queue = new();
    private readonly ScriptRunner scripts = new(beginJournal: doc =>
    {
        var before = ModelTools.CaptureWarnings(doc);
        return (op, previewToken, rev, created, changed, deleted) =>
            ModelTools.RecordCommit(doc, op, previewToken, rev, created, changed, deleted, before, ModelTools.CaptureWarnings(doc));
    });
    private readonly ExternalEvent wake;
    private readonly Dictionary<Document, long> revisions = [];
    private Document? suppressedReadDocument;
    private bool closed;

    internal Dispatcher() => wake = ExternalEvent.Create(this);
    public string GetName() => "RevitMCP";

    internal void Changed(object? sender, DocumentChangedEventArgs e)
    {
        var doc = e.GetDocument();
        if (doc == null || !doc.IsValidObject) return;
        if (suppressedReadDocument != null && suppressedReadDocument.IsValidObject && suppressedReadDocument.Equals(doc))
            return;
        revisions[doc] = revisions.GetValueOrDefault(doc) + 1;
    }

    internal void Closing(object? sender, DocumentClosingEventArgs e)
    {
        if (e.Document == null) return;
        revisions.Remove(e.Document);
        ModelTools.ReleaseDocumentId(e.Document);
        foreach (var session in sessions.Values)
            if (session.Document.IsValidObject && session.Document.Equals(e.Document))
                session.Revoke();
    }

    private long Revision(Document? doc)
    {
        if (doc == null || !doc.IsValidObject) return 0;
        PruneRevisions();
        return revisions.GetValueOrDefault(doc);
    }

    private void PruneRevisions()
    {
        if (revisions.Count <= 8) return;
        var stale = revisions.Keys.Where(d => !d.IsValidObject).ToArray();
        foreach (var d in stale) revisions.Remove(d);
    }

    internal bool HasTrust => scripts.HasTrust;
    internal void Revoke()
    {
        scripts.Revoke();
        foreach (var session in sessions.Values) session.Revoke();
    }

    internal Task<byte[]> Dispatch(Request request, string session, CancellationToken token)
    {
        try
        {
            if (!tools.TryGetValue(request.Name, out var tool))
                return Error("Unknown Revit tool.");
            tool.Validate(request.Arguments);
            if (ScriptRunner.IsCheck(request.Name, request.Arguments))
                return Task.Run(() =>
                {
                    try { return JsonSerializer.SerializeToUtf8Bytes(ScriptRunner.Check(request.Arguments, token)); }
                    catch (Exception e) { return JsonSerializer.SerializeToUtf8Bytes(Protocol.Error(e.Message)); }
                }, token);
            lock (queue)
            {
                if (closed || token.IsCancellationRequested) return Error(RevitQueue.Busy);
                if (wake.Raise() is not (ExternalEventRequest.Accepted or ExternalEventRequest.Pending))
                    return Error(RevitQueue.Busy);
                return queue.Enqueue(request, session, token);
            }
        }
        catch (Exception ex) { return Error(ex.Message); }
    }

    private static Task<byte[]> Error(string message) =>
        Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(Protocol.Error(message)));

    internal void Disconnect(string id)
    {
        lock (queue)
        {
            if (closed) return;
            departures.Enqueue(id);
            try { wake.Raise(); }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException) { } // Closing Revit.
        }
    }

    public void Execute(UIApplication app)
    {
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
                item = queue.Take();
                if (item == null) return;
            }
            try
            {
                item.Client.ThrowIfCancellationRequested();
                var result = RunOnUi(app, item);
                // Only plain data leaves the API context. Detached snapshots
                // prevent Revit objects from being accessed on a pipe thread.
                item.Reply.TrySetResult(result as byte[] ?? JsonSerializer.SerializeToUtf8Bytes(result));
            }
            catch (Exception e)
            {
                item.Reply.TrySetResult(JsonSerializer.SerializeToUtf8Bytes(Protocol.Error(e.Message)));
            }
        }
    }

    private object RunOnUi(UIApplication app, RevitQueue.Work item)
    {
        var (request, id, token) = item;
        var doc = app.ActiveUIDocument?.Document;
        if (sessions.TryGetValue(id, out var last) && (!last.Document.IsValidObject || !last.Document.Equals(doc)))
        {
            scripts.Disconnect(id);
            if (request.Name != "get_revit_project_info")
                throw new InvalidOperationException("Active document changed. Read get_revit_project_info before continuing.");
            last.Dispose();
            sessions.Remove(id);
            last = null;
        }
        if (request.Name == HouseCatalog.Sample.Name)
        {
            if (last == null || doc == null || request.Arguments.GetProperty("document_id").GetString() != ModelTools.DocumentId(doc))
                throw new InvalidOperationException("Read the active project first. The sample requires its current document ID.");
            return HouseSample.Build(app, doc, token);
        }
        if (doc != null && last == null) sessions[id] = last = new BimSession(doc);
        if (request.Name == BimCatalog.AutomaticCommit.Name || BimCatalog.Writes(request.Name))
        {
            if (doc == null || last == null || !last.ReadProject)
                throw new InvalidOperationException("Call get_revit_project_info on this connection before making changes.");
            return last.Execute(app, request, () => Revision(last.Document), token);
        }
        if (request.Name == "get_revit_project_info" && last != null) last.ReadProject = true;
        if (request.Name == "match_house_types")
            return TypeMatch.Find(doc ?? throw new InvalidOperationException("Open a project first."),
                PlanReader.Inspect(request.Arguments.GetProperty("plan")).Plan,
                request.Arguments.TryGetProperty("material_query", out var query) ? query.GetString() : null);
        // A successful focus capture or schedule audit rolls its temporary edits
        // back inside a TransactionGroup. Suppress revision bumps only for that
        // document during the synchronous read so unrelated documents still track
        // every change and no shared revision counter is ever rewound.
        if (request.Name is "capture_revit_view" or "export_element_snapshot" or "audit_schedule_capabilities" or "compare_schedules")
        {
            suppressedReadDocument = doc;
            try { return ModelTools.Run(app, request.Name, request.Arguments, token, last); }
            finally { suppressedReadDocument = null; }
        }
        return request.Name is "execute_revit_code" or "build_house"
            ? scripts.Run(app, request.Name, request.Arguments, id, () => Revision(doc), token)
            : ModelTools.Run(app, request.Name, request.Arguments, token, last);
    }

    public void Dispose()
    {
        lock (queue)
        {
            closed = true;
            queue.CancelPending();
            wake.Dispose();
        }
        scripts.Revoke();
        foreach (var session in sessions.Values) session.Dispose();
        sessions.Clear();
        revisions.Clear();
    }
}
