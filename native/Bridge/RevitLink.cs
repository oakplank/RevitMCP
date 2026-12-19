using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace RevitMCP;

internal sealed class RevitLink(int? selectedPid) : IDisposable
{
    private NamedPipeClientStream? pipe;
    private Process? revit;
    private bool lost;

    public int? Pid => revit?.Id;

    internal static Process SelectProcess(int? pid)
    {
        using var current = Process.GetCurrentProcess();
        var candidates = new List<Process>();
        foreach (Process p in Process.GetProcessesByName("Revit"))
        {
            try
            {
                if ((pid == null || p.Id == pid) && p.SessionId == current.SessionId &&
                    p.MainModule?.FileName is string path &&
                    FileVersionInfo.GetVersionInfo(Path.Combine(Path.GetDirectoryName(path)!,
                        "RevitAPI.dll")).FileMajorPart == Target.ApiMajor && !p.HasExited)
                {
                    candidates.Add(p);
                    continue;
                }
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { }
            p.Dispose();
        }
        if (candidates.Count == 1) return candidates[0];
        string pids = string.Join(", ", candidates.Select(p => p.Id));
        foreach (var candidate in candidates) candidate.Dispose();
        throw new InvalidOperationException(candidates.Count == 0
            ? $"Open Revit {Target.Year} in this Windows session and check the selected process ID."
            : $"Multiple Revit {Target.Year} instances ({pids}). Start this MCP server with --pid <number>.");
    }

    private async Task ConnectAsync(CancellationToken token)
    {
        if (lost) throw new InvalidOperationException(
            "Connection ended. Restart this MCP server and check the model before repeating any edit.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var target = SelectProcess(selectedPid);
        var candidate = new NamedPipeClientStream(".", Protocol.PipeName(target.Id),
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            TokenImpersonationLevel.Identification);
        try
        {
            await candidate.ConnectAsync(timeout.Token);
            Peer.CheckServer(candidate, target.Id);
            if (target.HasExited) throw new IOException("Revit closed during connection.");
            revit = target;
            pipe = candidate;
        }
        catch (Exception ex)
        {
            candidate.Dispose();
            target.Dispose();
            token.ThrowIfCancellationRequested();
            throw new IOException($"Cannot reach RevitMCP {Target.Version} in Revit {Target.Year}. After an update, restart Revit and the MCP client. Check that the add-in loaded under the same Windows account.", ex);
        }
    }

    // The MCP dispatcher guarantees one active call. Do not replay after
    // a timeout or a broken pipe. The last transaction may already have ended.
    public async Task<JsonElement> CallAsync(Request request, CancellationToken token)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(request);
        if (body.Length > Protocol.RequestLimit) throw new ArgumentException("Reduce the request to 512 KiB.");
        if (pipe == null) await ConnectAsync(token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            await Protocol.WriteAsync(pipe!, body, Protocol.RequestLimit, deadline.Token);
            var bytes = await Protocol.ReadAsync(pipe!, Protocol.ReplyLimit, deadline.Token);
            return JsonSerializer.Deserialize<JsonElement>(bytes);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or JsonException or InvalidDataException or InvalidOperationException)
        {
            Dispose();
            lost = true;
            string message = request.Name == "get_revit_project_info"
                ? "Revit disconnected during the project check. Check the installed version, restart Revit and reconnect the MCP client."
                : "Revit connection ended during a request. Outcome unknown. Restart the MCP server and inspect the model before retrying.";
            throw new IOException(message, ex);
        }
    }

    public void Dispose()
    {
        pipe?.Dispose();
        revit?.Dispose();
        pipe = null;
        revit = null;
    }
}
