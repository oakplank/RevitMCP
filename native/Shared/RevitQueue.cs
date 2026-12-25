using System.Text.Json;

namespace RevitMCP;

// Only queued requests expire. Removing a node under this lock hands ownership
// to either the timer or the UI thread, never both.
internal sealed class RevitQueue(int timeoutMs = 30_000, Func<bool>? reviewing = null)
{
    internal sealed record Work(Request Request, string Session, CancellationToken Client)
    {
        internal readonly TaskCompletionSource<byte[]> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly long QueuedAt = Environment.TickCount64;
    }

    internal const string Busy = "Revit is busy. This request did not run. Finish any active command or dialog.";
    internal static byte[] NotStarted(string message, string reason = "busy") =>
        JsonSerializer.SerializeToUtf8Bytes(new { is_error = true, status = "not_started", reason, error = message });
    private static readonly byte[] Late = NotStarted(Busy, "busy");
    private static readonly byte[] Waiting = NotStarted(
        "Another RevitMCP request is waiting for review in Revit. This request did not run.", "review_open");
    private byte[] Expired => reviewing?.Invoke() == true ? Waiting : Late;
    private static readonly byte[] Cancelled = NotStarted("Cancelled before Revit started this request.", "cancelled");
    private readonly LinkedList<Work> pending = new();

    internal Task<byte[]> Enqueue(Request request, string session, CancellationToken client)
    {
        lock (pending)
        {
            if (client.IsCancellationRequested) return Task.FromResult(Cancelled);
            if (pending.Count >= 16) return Task.FromResult(Expired);
            return Watch(pending.AddLast(new Work(request, session, client)));
        }
    }

    private async Task<byte[]> Watch(LinkedListNode<Work> node)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(node.Value.Client);
        deadline.CancelAfter(timeoutMs);
        using var registration = deadline.Token.Register(() =>
        {
            lock (pending)
            {
                if (node.List == null) return;
                pending.Remove(node);
                node.Value.Reply.TrySetResult(node.Value.Client.IsCancellationRequested ? Cancelled : Expired);
            }
        });
        return await node.Value.Reply.Task.ConfigureAwait(false);
    }

    internal bool Any { get { lock (pending) return pending.Count != 0; } }

    internal Work? Take()
    {
        lock (pending)
        {
            while (pending.First is { } node)
            {
                pending.RemoveFirst();
                var item = node.Value;
                // A delayed timer must not let an expired edit run.
                if (!item.Client.IsCancellationRequested && Environment.TickCount64 - item.QueuedAt < timeoutMs)
                    return item;
                item.Reply.TrySetResult(item.Client.IsCancellationRequested ? Cancelled : Expired);
            }
            return null;
        }
    }

    internal static readonly byte[] Paused = NotStarted("RevitMCP is paused. This request did not run. Resume from Add-Ins > RevitMCP > Session.", "paused");

    internal void RejectPending()
    {
        lock (pending)
        {
            foreach (var item in pending) item.Reply.TrySetResult(Paused);
            pending.Clear();
        }
    }

    internal void CancelPending()
    {
        lock (pending)
        {
            foreach (var item in pending) item.Reply.TrySetCanceled();
            pending.Clear();
        }
    }
}
