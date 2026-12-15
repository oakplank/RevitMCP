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
        .Append(HouseCatalog.Host).Append(HouseCatalog.MatchHost).Append(HouseCatalog.Sample).ToDictionary(t => t.Name);
    private readonly Dictionary<string, Document> documents = [];
    private readonly ConcurrentQueue<string> departures = new();
    private readonly RevitQueue queue = new();
    private readonly ScriptRunner scripts = new();
    private readonly ExternalEvent wake;
    private bool closed;
    private long revision;

    internal Dispatcher() => wake = ExternalEvent.Create(this);
    public string GetName() => "RevitMCP";
    internal void Changed(object? sender, DocumentChangedEventArgs e) => ++revision;
    internal bool HasTrust => scripts.HasTrust;
    internal void Revoke() => scripts.Revoke();

    internal Task<byte[]> Dispatch(Request request, string session, CancellationToken token)
    {
        try
        {
            if (!tools.TryGetValue(request.Name, out var tool))
                return Error("Unknown Revit tool.");
            tool.Validate(request.Arguments);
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
                    documents.Remove(id);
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
                item.Reply.TrySetResult(JsonSerializer.SerializeToUtf8Bytes(result));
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
        if (documents.TryGetValue(id, out var last) && (!last.IsValidObject || !last.Equals(doc)))
        {
            scripts.Disconnect(id);
            if (request.Name != "get_revit_project_info")
                throw new InvalidOperationException("Active document changed. Read get_revit_project_info before continuing.");
            documents.Remove(id);
        }
        if (request.Name == HouseCatalog.Sample.Name)
        {
            if (last == null || doc == null || request.Arguments.GetProperty("document_id").GetString() != ModelTools.DocumentId(doc))
                throw new InvalidOperationException("Read the active project first. The sample requires its current document ID.");
            return HouseSample.Build(app, doc, token);
        }
        if (doc != null) documents[id] = doc;
        if (request.Name == "match_house_types")
            return TypeMatch.Find(doc ?? throw new InvalidOperationException("Open a project first."),
                PlanReader.Inspect(request.Arguments.GetProperty("plan")).Plan,
                request.Arguments.TryGetProperty("material_query", out var query) ? query.GetString() : null);
        return request.Name is "execute_revit_code" or "build_house"
            ? scripts.Run(app, request.Name, request.Arguments, id, () => revision, token)
            : ModelTools.Run(app, request.Name, request.Arguments, token);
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
        documents.Clear();
    }
}
