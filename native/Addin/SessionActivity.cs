using System.Text.Json;

namespace RevitMCP.Addin;

// No request arguments, result contents, document names, paths or script
// bodies belong in this log. The panel can inspect all connections. A pipe
// can ask for its own timings and aggregate queue depth, even if Revit is busy.
internal sealed class SessionActivity
{
    internal sealed record Row(string Connection, string Operation, string Outcome, DateTimeOffset At,
        long QueueMs, long WorkMs, long ReviewMs, int Bytes);
    private sealed class Ticket(string connection, string operation)
    {
        internal readonly string Connection = connection;
        internal string Operation = operation;
        internal readonly DateTimeOffset At = DateTimeOffset.UtcNow;
        internal readonly long Arrived = Environment.TickCount64;
        internal long? Started;
        internal long Review;
        internal long? Reviewing;
        internal Row Sample(string? outcome = null, int bytes = 0)
        {
            long now = Environment.TickCount64, start = Started ?? now;
            long review = Review + (Reviewing is long t ? now - t : 0);
            return new(Connection, Operation, outcome ?? (Reviewing != null ? "review" : Started != null ? "running" : "queued"),
                At, start - Arrived, Math.Max(0, now - start - review), review, bytes);
        }
    }

    private readonly Dictionary<string, Ticket> active = [];
    private readonly Queue<Row> recent = new(64);
    // A connection can ask for 30 of its own rows, however busy the others are.
    private readonly Dictionary<string, Queue<Row>> connections = [];
    private readonly HashSet<string> automatic = [];
    [ThreadStatic] private static Ticket? current;

    internal void Connected(string session) { lock (active) connections[session] = new(30); }
    internal void Disconnected(string session) { lock (active) { connections.Remove(session); automatic.Remove(session); } }
    internal int Connections { get { lock (active) return connections.Count; } }
    internal int Queued { get { lock (active) return active.Values.Count(t => t.Started == null); } }
    private static bool InReview(Ticket t) { lock (t) return t.Reviewing != null; }
    internal bool AwaitingReview { get { lock (active) return active.Values.Any(InReview); } }
    // Connected clients that have asked to commit without a review (--auto-edit, --auto-build).
    internal string[] Automatic { get { lock (active) return automatic.Order().ToArray(); } }
    internal void MarkAutomatic(string session) { lock (active) if (connections.ContainsKey(session)) automatic.Add(session); }
    internal string? Phase(string session)
    {
        lock (active) return active.TryGetValue(session, out var t) ? InReview(t) ? "waiting_for_review" : t.Started != null ? "running" : "queued" : null;
    }
    internal static string? Reviewer => current?.Connection;

    internal async Task<byte[]> Measure(string session, string operation, bool compile, Func<Task<byte[]>> submit)
    {
        var ticket = new Ticket(session, operation);
        if (compile) ticket.Started = ticket.Arrived;
        lock (active) active.Add(session, ticket);
        string outcome = "cancelled";
        int bytes = 0;
        try
        {
            var reply = await submit().ConfigureAwait(false);
            bytes = reply.Length;
            outcome = Outcome(reply);
            return reply;
        }
        finally
        {
            lock (active)
            {
                active.Remove(session);
                Row row;
                lock (ticket) row = ticket.Sample(outcome, bytes);
                if (recent.Count == 64) recent.Dequeue();
                recent.Enqueue(row);
                if (connections.TryGetValue(session, out var own))
                {
                    if (own.Count == 30) own.Dequeue();
                    own.Enqueue(row);
                }
            }
        }
    }

    private static string Outcome(byte[] reply)
    {
        try
        {
            var reader = new Utf8JsonReader(reply);
            string result = "completed";
            while (reader.Read() && reader.TokenStartIndex < 2048)
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                bool error = reader.ValueTextEquals("is_error"), status = reader.ValueTextEquals("status"),
                    transaction = reader.ValueTextEquals("transaction"), reason = reader.ValueTextEquals("reason");
                if (!reader.Read()) break;
                if (error && reader.TokenType == JsonTokenType.True) result = "failed";
                if (reader.TokenType != JsonTokenType.String) continue;
                if (status && reader.ValueTextEquals("incomplete")) return "failed";
                if (status && reader.ValueTextEquals("not_started")) result = "not_started";
                if (reason && result == "not_started")
                {
                    if (reader.ValueTextEquals("declined")) return "declined";
                    if (reader.ValueTextEquals("cancelled")) return "cancelled";
                    if (reader.ValueTextEquals("review_expired")) return "expired";
                }
                if (transaction)
                {
                    if (reader.ValueTextEquals("Unknown")) return "unknown";
                    if (reader.ValueTextEquals("Committed")) return "committed";
                    if (reader.ValueTextEquals("RolledBack")) return result == "failed" ? result : "rolled_back";
                }
            }
            return result;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return "unknown"; }
    }

    internal void Start(string session)
    {
        lock (active)
        {
            current = active.GetValueOrDefault(session);
            if (current != null) current.Started = Environment.TickCount64;
        }
    }
    internal static void End() => current = null;

    // Once Revit validates a one-use preview token it knows the operation
    // behind commit_bim_edit. Never put user-supplied arguments in this label.
    internal static void CommitOperation(string operation)
    {
        if (current is { } ticket) lock (ticket) ticket.Operation = operation;
    }

    internal static void Reviewing(bool value)
    {
        if (current is not { } ticket) return;
        lock (ticket)
        {
            if (value) ticket.Reviewing = Environment.TickCount64;
            else if (ticket.Reviewing is long start)
            {
                ticket.Review += Environment.TickCount64 - start;
                ticket.Reviewing = null;
            }
        }
    }

    internal Row[] Rows(int limit, string? session = null)
    {
        lock (active)
        {
            var now = active.Values.Where(t => session == null || t.Connection == session).Select(t => { lock (t) return t.Sample(); });
            IEnumerable<Row> past = session == null ? recent : connections.GetValueOrDefault(session) ?? [];
            return now.Concat(past.Reverse()).Take(limit).ToArray();
        }
    }

    internal byte[] Report(string session, JsonElement args, bool paused)
    {
        lock (active)
        {
            int limit = args.TryGetProperty("activity_limit", out var n) ? n.GetInt32() : 5;
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                status = "success", process_id = Environment.ProcessId, paused, connections = Connections,
                queued = Queued, running = active.Count - Queued, waiting_for_review = AwaitingReview, scope = "this_connection",
                recent = Rows(limit, session).Select(r => new
                {
                    operation = r.Operation, outcome = r.Outcome, received_utc = r.At,
                    queue_ms = r.QueueMs, work_ms = r.WorkMs, review_ms = r.ReviewMs, reply_bytes = r.Bytes
                }).ToArray()
            });
        }
    }
}
