using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace RevitMCP.Addin;

// No Autodesk types or calls on these worker threads. Each connection gets a
// fresh session, independent of any MCP client identity in the request.
internal sealed class PipeServer(
    string pipeName,
    string bridgePath,
    Func<Request, string, CancellationToken, Task<byte[]>> dispatch,
    Action<string> disconnected) : IDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim connections = new(8);
    internal string? Failure { get; private set; }

    private NamedPipeServerStream Listen(bool first = false)
    {
        // Enforce local access before a connection is accepted. A network
        // logon is denied even if the caller uses the same Windows account.
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new PipeSecurity();
        acl.SetOwner(identity.User!);
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 9, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : 0), 0, 0, acl);
    }

    public void Start()
    {
        var first = Listen(first: true); // Reject a pre-existing pipe with this name.
        _ = Task.Run(() => AcceptAsync(first, stop.Token));
    }

    private async Task AcceptAsync(NamedPipeServerStream next, CancellationToken shutdown)
    {
        try
        {
            while (true)
            {
                await connections.WaitAsync(shutdown);
                await next.WaitForConnectionAsync(shutdown);
                var client = next;
                next = Listen();
                _ = Task.Run(() => ServeAsync(client, shutdown));
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (Exception ex) { Failure = ex.Message; }
        finally { next.Dispose(); }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken shutdown)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        string? id = null;
        try
        {
            Peer.CheckClient(pipe, bridgePath);
            id = Guid.NewGuid().ToString("N");
            Task<byte[]> Read() => Protocol.ReadAsync(pipe, Protocol.RequestLimit, session.Token);
            var next = Read();
            while (true)
            {
                var request = Protocol.ParseRequest(await next);
                // Watch for EOF even while Revit is busy. The bridge serializes
                // calls, so another frame before a reply is a protocol error.
                next = Read();
                var work = dispatch(request, id, session.Token);
                if (await Task.WhenAny(work, next) != work) return;
                byte[] result = await work;
                if (result.Length > Protocol.ReplyLimit)
                    result = JsonSerializer.SerializeToUtf8Bytes(Protocol.Error(
                        "Result too large. Check the model before retrying. Request fewer elements or smaller images."));
                await Protocol.WriteAsync(pipe, result, Protocol.ReplyLimit, session.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or
            UnauthorizedAccessException or InvalidOperationException or ArgumentException or
            System.ComponentModel.Win32Exception or JsonException or InvalidDataException)
        {
            System.Diagnostics.Trace.WriteLine($"RevitMCP connection closed ({ex.GetType().Name}): {ex.Message}");
        }
        finally
        {
            session.Cancel();
            pipe.Dispose();
            if (id != null) disconnected(id);
            connections.Release();
        }
    }

    public void Dispose() => stop.Cancel();
}
