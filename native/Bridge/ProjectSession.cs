using System.Text.Json;

namespace RevitMCP;

// A pipe may reconnect, or a project may be reopened under the same name.
// Keep the last explicit project check on this bridge. Never reuse its identity
// to authorize an edit. Revit still validates every document_id.
internal sealed class ProjectSession
{
    internal readonly record struct Reply(JsonElement Value, string? Source);
    private sealed record Ticket(string Id, string? Source, long? Check)
    {
        internal JsonElement? CheckedProject { get; set; }
    }
    private readonly List<Ticket> tickets = [];
    private long checks;
    private bool confirmed, earlyRead;
    private volatile bool awaitingCheck;
    private string? title;
    private volatile string? current;
    internal string? Current => awaitingCheck ? null : current;

    // Called inside the MCP semaphore. A deferred read belongs to the project
    // at submission, even if the result is collected after another project check.
    internal Reply Observe(Request request, JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object ||
            result.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True)
            return new(result, null);

        string? source = Current;
        long? check = null;
        Ticket? ticket = null;
        if (request.Name == BimCatalog.Job.Name)
        {
            if (!request.Arguments.GetProperty("action").ValueEquals("result") ||
                result.TryGetProperty("job_id", out _)) return new(result, null);
            var id = request.Arguments.GetProperty("job_id");
            ticket = tickets.Find(t => id.ValueEquals(t.Id));
            source = ticket?.Source;
            check = ticket?.Check;
        }
        else
        {
            if (request.Name == "get_revit_project_info" && !request.ImplicitProjectRead) check = ++checks;
            else if (!confirmed && request.Name != "get_revit_diagnostics") earlyRead = true;
            if (result.TryGetProperty("job_id", out var job) && job.ValueKind == JsonValueKind.String)
            {
                // Revit may already have switched. The old identity cannot
                // label a later read until this check has been collected.
                if (check.HasValue) awaitingCheck = true;
                if (tickets.Count >= 32) tickets.RemoveAt(0);
                tickets.Add(new(job.GetString()!, source, check));
                return new(result, null);
            }
        }

        if (result.TryGetProperty("document_id", out var doc) && doc.ValueKind is JsonValueKind.Null or JsonValueKind.String)
            source = doc.GetString();
        if (check != null && doc.ValueKind is JsonValueKind.Null or JsonValueKind.String)
        {
            if (check != checks)
                return new(Warn(result, "An older project check. Call get_revit_project_info again before using any IDs."), source);
            if (ticket?.CheckedProject is { } prior) return new(prior, source);
            string? next = result.TryGetProperty("document_title", out var name) ? name.GetString() : null;
            if (confirmed && current != source)
                result = Protocol.ProjectChanged(result, current, title);
            else if (!confirmed && earlyRead && !result.TryGetProperty("project_changed", out _))
                result = Warn(result, "Earlier reads had no confirmed project. Check their targets in this document before editing.");
            // The home screen has no document to confirm or warn about on first open.
            confirmed |= source != null;
            current = source;
            title = next;
            awaitingCheck = false;
            if (ticket != null) ticket.CheckedProject = result;
        }
        else if (request.Name == BimCatalog.Job.Name && confirmed && !awaitingCheck && source != null && current != source)
            result = Warn(result, "This job belongs to a different document. Do not reuse its IDs, sets or previews.");
        return new(result, source);
    }

    private static JsonElement Warn(JsonElement result, string warning)
    {
        var fields = result.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        fields["project_warning"] = JsonSerializer.SerializeToElement(warning);
        return JsonSerializer.SerializeToElement(fields);
    }
}
