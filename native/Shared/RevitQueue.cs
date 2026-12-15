using System.Text.Json;

namespace RevitMCP;

// Only queued requests expire. Removing a node under this lock hands ownership
// to either the timer or the UI thread, never both.
internal sealed class RevitQueue(int timeoutMs = 30_000)
{
    internal sealed record Work(Request Request, string Session, CancellationToken Client)
    {
        internal readonly TaskCompletionSource<byte[]> Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly long QueuedAt = Environment.TickCount64;
    }

    internal const string Busy = "Revit is busy. Nothing ran. Close any dialog and try again.";
    private static readonly byte[] Expired = JsonSerializer.SerializeToUtf8Bytes(Protocol.Error(Busy));
    private readonly LinkedList<Work> pending = new();

    internal Task<byte[]> Enqueue(Request request, string session, CancellationToken client)
    {
        lock (pending)
        {
            if (pending.Count >= 16 || client.IsCancellationRequested) return Task.FromResult(Expired);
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
                node.Value.Reply.TrySetResult(Expired);
            }
        });
        return await node.Value.Reply.Task.ConfigureAwait(false);
    }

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
                item.Reply.TrySetResult(Expired);
            }
            return null;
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
