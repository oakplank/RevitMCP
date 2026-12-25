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
    private string? interruptedExport;
    private object? interruptedOperation;
    // Keep paths only in the bridge that submitted the export. Status on a
    // second connection must not disclose a project folder.
    private readonly List<(string Id, string Folder)> exports = [];
    private int? last;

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
            ? pid != null ? $"Revit {Target.Year} process {pid} is unavailable. Check --pid and restart the MCP client if the process changed."
                : $"Open Revit {Target.Year} in this Windows session."
            : $"Multiple Revit {Target.Year} instances ({pids}). Start this MCP server with --pid <number>.");
    }

    private static bool Exited(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return process.HasExited; }
        catch (ArgumentException) { return true; }
    }

    private async Task ConnectAsync(bool projectCheck, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        // Only an explicit project read can follow a restart. --pid stays pinned.
        int? pid = selectedPid ?? last;
        if (projectCheck && selectedPid == null && last is int previous && Exited(previous)) pid = null;
        var target = SelectProcess(pid);
        var candidate = new NamedPipeClientStream(".", Protocol.PipeName(target.Id),
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            TokenImpersonationLevel.Identification);
        try
        {
            await candidate.ConnectAsync(timeout.Token);
            Peer.CheckServer(candidate, target.Id);
            if (target.HasExited) throw new IOException("Revit closed during connection.");
            revit = target;
            last = target.Id;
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
        string? ticket = request.Name == BimCatalog.Job.Name ? request.Arguments.GetProperty("job_id").GetString() : null;
        string? folder = request.IsExport && request.Arguments.TryGetProperty("output_directory", out var directory)
            ? directory.GetString() : ticket == null ? null : exports.Find(p => p.Id == ticket).Folder;
        bool check = request.Name == "get_revit_project_info" && !request.ImplicitProjectRead;
        if (revit?.HasExited == true)
        {
            Dispose();
            lost = true;
            if (folder != null && ticket != null) interruptedExport = ExportWarning(folder);
        }
        // Status is backed by the listener, so it can answer while the Revit UI
        // is still busy. It must not accept a new model on the client's behalf.
        bool status = request.Name == BimCatalog.Job.Name && request.Arguments.TryGetProperty("action", out var action) &&
            action.ValueEquals("status") || request.Name == "get_revit_diagnostics" &&
            request.Arguments.TryGetProperty("activity_only", out var activity) && activity.ValueKind == JsonValueKind.True;
        if (lost && status && last is int prior && Exited(prior))
            throw new InvalidOperationException("The Revit process closed. Its jobs and activity are no longer available. " +
                (folder != null ? ExportWarning(folder) + " " : "") +
                (selectedPid == null ? "Call get_revit_project_info to reconnect." : "Check --pid and restart this MCP client."));
        if (lost && !check && !status) throw new InvalidOperationException("The Revit connection ended. This request did not run. " +
            (interruptedExport == null ? Recover : interruptedExport + " Call get_revit_project_info to reconnect."));
        // A deferred ticket cannot confirm which project is open.
        if (lost) request = request with { DeferAfterSeconds = 0 };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(request);
        if (body.Length > Protocol.RequestLimit) throw new ArgumentException("Reduce the request to 512 KiB.");
        if (pipe == null) await ConnectAsync(check, token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(request.ReplyTimeout);
        try
        {
            await Protocol.WriteAsync(pipe!, body, Protocol.RequestLimit, deadline.Token);
            var bytes = await Protocol.ReadAsync(pipe!, Protocol.ReplyLimit, deadline.Token);
            var reply = JsonSerializer.Deserialize<JsonElement>(bytes);
            if (reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("connection", out var state)
                && state.ValueEquals("refused")) Dispose(); // No session was made. A later call may connect.
            else if (check && reply.TryGetProperty("document_id", out _) && !reply.TryGetProperty("job_id", out _) &&
                !(reply.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True))
            {
                lost = false;
                if (interruptedExport != null || interruptedOperation != null)
                {
                    // A cancelled MCP call receives no reply. Carry its warning
                    // through the explicit reconnect, including a direct one.
                    var project = reply.Deserialize<Dictionary<string, JsonElement>>()!;
                    if (interruptedExport != null) project["export_warning"] = JsonSerializer.SerializeToElement(interruptedExport);
                    if (interruptedOperation != null) project["interrupted_operation"] = JsonSerializer.SerializeToElement(interruptedOperation);
                    interruptedExport = null;
                    interruptedOperation = null;
                    return JsonSerializer.SerializeToElement(project);
                }
            }
            if (request.IsExport && folder != null && reply.TryGetProperty("job_id", out var id)
                && id.ValueKind == JsonValueKind.String && !reply.TryGetProperty("is_error", out _))
            {
                exports.Add((id.GetString()!, folder));
                if (exports.Count > 32) exports.RemoveAt(0);
            }
            else if (ticket != null && folder != null && request.Arguments.GetProperty("action").ValueEquals("result")
                && !reply.TryGetProperty("job_id", out _))
            {
                exports.RemoveAll(p => p.Id == ticket);
                if (reply.TryGetProperty("is_error", out _) && !reply.TryGetProperty("output_directory", out _))
                {
                    var failed = reply.Deserialize<Dictionary<string, JsonElement>>()!;
                    failed["export_warning"] = JsonSerializer.SerializeToElement(ExportWarning(folder));
                    return JsonSerializer.SerializeToElement(failed);
                }
            }
            return reply;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or JsonException or InvalidDataException or InvalidOperationException)
        {
            Dispose();
            lost = true; // Another project can be active by now, so even a read needs the project check first.
            // A failed write does not prove that the other end received nothing.
            string message = deadline.IsCancellationRequested && !token.IsCancellationRequested
                ? $"The {request.ReplyTimeout.TotalMinutes:0}-minute Revit time limit elapsed. "
                : "The Revit connection ended. ";
            if (ticket != null)
                message += "Use revit_job action=status with the same job_id if Revit is still running. ";
            if (folder != null)
            {
                interruptedExport = ExportWarning(folder);
                throw new IOException(message + interruptedExport + " Call get_revit_project_info to reconnect.", ex);
            }
            if (!status && MayKeep(request))
            {
                // A client timeout can discard even our error reply. Retain no
                // request body. A ticket or token can identify the lost result.
                interruptedOperation ??= new
                {
                    operation = request.Name == BimCatalog.AutomaticCommit.Name ? "commit_bim_edit" : request.Name,
                    job_id = ticket,
                    document_id = request.Arguments.TryGetProperty("document_id", out var doc) ? doc.GetString() : null,
                    preview_token = request.Arguments.TryGetProperty("preview_token", out var key) ? key.GetString() : null,
                    note = "Outcome unknown. Inspect the model and execution journal before repeating any edit. After Save As, check the new file too."
                };
                message += "Outcome unknown. ";
            }
            else message += "Previews and trust ended with it. ";
            throw new IOException(message + Recover, ex);
        }
    }

    private static string ExportWarning(string folder) =>
        $"Export outcome unknown. Files may still be written. Inspect output_directory '{folder}' before exporting again.";

    private const string Recover = "Call get_revit_project_info to reconnect. Before repeating a commit, find its preview_token in get_execution_journal and check the model.";

    // A poll may refer to a commit. A C# body can also have effects outside Revit.
    private static bool MayKeep(Request request) =>
        request.Name == BimCatalog.AutomaticCommit.Name || request.Name == HouseCatalog.Sample.Name || request.Name == BimCatalog.Job.Name ||
        BimCatalog.Entries.TryGetValue(request.Name, out var entry) && entry.Action is BimAction.Commit or BimAction.Ui ||
        request.Name == "execute_revit_code" && !(request.Arguments.TryGetProperty("mode", out var scriptMode) && scriptMode.ValueEquals("check")) ||
        request.Name == "build_house" && request.Arguments.TryGetProperty("mode", out var mode) && mode.ValueEquals("commit");

    public void Dispose()
    {
        pipe?.Dispose();
        revit?.Dispose();
        pipe = null;
        revit = null;
    }
}
