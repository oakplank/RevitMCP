using System.Security.Cryptography;
using System.Text.Json;

namespace RevitMCP.Addin;

// Only detached reply bytes live here. Revit work still runs once through
// Dispatcher. The pipe owns cancellation, approvals and the full response.
internal sealed class RevitJobs : IDisposable
{
    private sealed class Job(string owner, CancellationTokenSource cancellation)
    {
        internal readonly string Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        internal readonly string Owner = owner;
        internal CancellationTokenSource? Running = cancellation;
        internal string Status = "working";
        internal string? Transaction, Reason;
        internal bool Disconnected;
        private string? stop;
        internal void Stop(string cause) => Interlocked.CompareExchange(ref stop, cause, null);
        internal string? StopReason => Volatile.Read(ref stop);
        internal long Finished;
        internal byte[]? Result;
    }

    private readonly List<Job> jobs = [];
    private readonly Timer sweep;
    private const int LifetimeMs = 300_000;
    private const int MaxBytes = 64 * 1024 * 1024;

    private readonly Func<string, string?>? phase;
    internal RevitJobs(Func<string, string?>? phase = null)
    {
        this.phase = phase;
        sweep = new Timer(_ => { lock (jobs) Trim(); }, null, 60_000, 60_000);
    }

    internal string? ActiveId(string owner)
    {
        lock (jobs) return jobs.Find(j => j.Owner == owner && j.Running != null)?.Id;
    }

    // The pipe processes requests serially. Only a call that outlasts the
    // configured wait gets an ID. Fast calls keep their normal reply.
    internal async Task<byte[]> Run(string owner, int seconds, CancellationToken client,
        Func<CancellationToken, Task<byte[]>> submit, TimeSpan? timeout = null)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(client);
        source.CancelAfter(timeout ?? TimeSpan.FromMinutes(3));
        Job? job = null;
        try
        {
            var work = submit(source.Token);
            try { return await work.WaitAsync(TimeSpan.FromSeconds(seconds)).ConfigureAwait(false); }
            catch (TimeoutException) when (!client.IsCancellationRequested)
            {
                job = new Job(owner, source);
                // Remember the first signal even if the pipe later disconnects.
                source.Token.Register(() => job.Stop(client.IsCancellationRequested ? "disconnected" : "time_limit"));
                lock (jobs) jobs.Add(job);
                _ = Complete(job, work, client);
                lock (jobs) return Ticket(job, owner);
            }
        }
        finally
        {
            if (job == null) source.Dispose();
        }
    }

    private async Task Complete(Job job, Task<byte[]> work, CancellationToken client)
    {
        string status = "failed";
        string? transaction = null, reason = null;
        byte[] result;
        try
        {
            result = await work.ConfigureAwait(false);
            using var parsed = JsonDocument.Parse(result);
            var data = parsed.RootElement;
            if (!data.TryGetProperty("is_error", out var error) || error.ValueKind != JsonValueKind.True)
                status = "completed";
            else if (data.TryGetProperty("status", out var outcome) && outcome.ValueEquals("not_started"))
                status = "not_started";
            if (status != "completed" && data.TryGetProperty("reason", out var why) && why.ValueKind == JsonValueKind.String)
                reason = why.GetString() switch
                {
                    "busy" or "review_open" or "redo_pending" or "paused" or "review_expired" or "declined" or "cancelled" or
                    "disconnected" or "time_limit" or "export_incomplete" or "outcome_unknown" or
                    "document_changed" or "view_changed" or "selection_changed" or "model_changed" or "expired" or
                    "project_check_required" or "no_pending_preview" or "token_mismatch" or "already_committed" or
                    "revit_warning" or "revit_error" => why.GetString(),
                    _ => null
                };
            if (job.StopReason is { } stop)
            {
                // Status and result must describe the same outcome. A deadline
                // can pass while Revit is still writing a successful export.
                if (stop == "time_limit" && data.TryGetProperty("cancel_requested", out _) && data.TryGetProperty("output_directory", out _))
                {
                    var export = data.Deserialize<Dictionary<string, JsonElement>>()!;
                    export.Remove("cancel_requested");
                    export["time_limit_reached"] = JsonSerializer.SerializeToElement(true);
                    result = JsonSerializer.SerializeToUtf8Bytes(export);
                }
                else if (reason == "cancelled" && stop != reason)
                {
                    reason = stop;
                    var reply = data.Deserialize<Dictionary<string, JsonElement>>()!;
                    reply["reason"] = JsonSerializer.SerializeToElement(stop);
                    if (stop == "time_limit")
                    {
                        string detail = reply.TryGetValue("error", out var message) ? message.ToString() : "";
                        reply["error"] = JsonSerializer.SerializeToElement($"Revit time limit reached. {detail} Check the outcome before trying a smaller request.");
                    }
                    result = JsonSerializer.SerializeToUtf8Bytes(reply);
                }
            }
            if (data.TryGetProperty("transaction", out var state) && state.GetString() is "Committed" or "RolledBack" or "Unknown")
                transaction = state.GetString();
            if (result.Length > Protocol.ReplyLimit)
                result = Error("Result too large. Inspect the job status and execution journal before retrying.");
        }
        catch (OperationCanceledException)
        {
            reason = job.StopReason ?? "cancelled";
            result = JsonSerializer.SerializeToUtf8Bytes(new { is_error = true, reason,
                error = "The request stopped. Check its outcome before retrying." });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            result = Error("Revit did not return a complete response. Check the model before retrying.");
        }
        lock (jobs)
        {
            job.Running!.Dispose();
            job.Running = null;
            job.Reason = reason;
            job.Finished = Environment.TickCount64;
            job.Status = status;
            job.Transaction = transaction;
            if (!job.Disconnected && !client.IsCancellationRequested) job.Result = result;
            Trim();
        }
    }

    // A new pipe with the private ticket can recover the outcome only.
    // It cannot retrieve model data, use the preview or cancel another client.
    internal byte[] Control(string owner, JsonElement args)
    {
        BimCatalog.Job.Validate(args);
        var key = args.GetProperty("job_id");
        string action = args.GetProperty("action").GetString()!;
        lock (jobs)
        {
            Trim();
            var job = jobs.Find(j => key.ValueEquals(j.Id));
            if (job == null) return Error("Unknown or expired job_id. For a commit, check get_execution_journal by preview_token. Inspect the model or output folder before repeating any action.");
            if (action != "status" && owner != job.Owner)
                return Error("Only status is available after reconnecting.");
            if (action == "result" && job.Running == null)
                return job.Result ?? Error("Response expired. Use status. For a commit, check get_execution_journal by preview_token and inspect the model.");
            if (action == "cancel" && job.Running is { IsCancellationRequested: false } source)
            {
                job.Stop("cancelled");
                source.Cancel();
            }
            return Ticket(job, owner);
        }
    }

    private byte[] Ticket(Job job, string owner) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        job_id = job.Id,
        status = job.Running?.IsCancellationRequested == true ? "cancel_requested" : job.Status,
        phase = job.Running == null ? null : phase?.Invoke(job.Owner),
        reason = job.Reason ?? (job.Running != null && job.StopReason is "time_limit" or "disconnected" ? job.StopReason : null),
        transaction = job.Transaction,
        result_available = job.Result != null && job.Owner == owner,
        retry_after_ms = job.Running == null ? (int?)null : 1000
    });

    private static byte[] Error(string message) => JsonSerializer.SerializeToUtf8Bytes(Protocol.Error(message));

    internal void Disconnect(string owner)
    {
        lock (jobs)
            foreach (var job in jobs.Where(j => j.Owner == owner))
            {
                job.Disconnected = true;
                job.Result = null;
            }
    }

    private void Trim()
    {
        long now = Environment.TickCount64;
        jobs.RemoveAll(j => j.Running == null && now - j.Finished >= LifetimeMs);
        var finished = jobs.Where(j => j.Running == null).OrderByDescending(j => j.Finished).ToArray();
        long bytes = 0;
        foreach (var job in finished)
        {
            bytes += job.Result?.Length ?? 0;
            if (bytes > MaxBytes) job.Result = null;
        }
        foreach (var job in finished.Skip(32)) jobs.Remove(job);
    }

    public void Dispose()
    {
        sweep.Dispose();
        lock (jobs) jobs.Clear();
    }
}
