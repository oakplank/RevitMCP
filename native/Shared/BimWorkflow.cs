using System.Text.Json;
using System.Text.Json.Nodes;

namespace RevitMCP;

internal static partial class BimCatalog
{
    internal const string Workflow = "plan_and_execute_workflow";

    private static IEnumerable<BimOperation> Workflows()
    {
        yield return Op("bim_project", Workflow,
            "Preview 1 to 64 fixed BIM edits as one Undo step. Each step uses operation and input without document_id, capture, capture_view_id, capture_placement_id, pixel_size or verify_snapshot_id. In ID fields use $1 for one result of step 1, or $1.2 for the second item in its result_ids. Both indices start at 1. Only earlier steps may be referenced. No deletion, UI actions, C#, builds, reads or nested workflows. A later step must preserve earlier measurements. Use one updates list for parameter exceptions. Review attention for skips, view scope and type changes. capture=target uses the last targeted view. report=steps (default with --discover) gives IDs and key measurements. Read a step with get_workflow_result or request report=full.",
            new()
            {
                ["report"] = One("steps", "full"),
                ["steps"] = Many(Obj(new() { ["operation"] = Str(80), ["input"] = new { type = "object" } }, "operation", "input"), 64)
            }, ["steps"], BimAction.Preview, args =>
            {
                int index = 0;
                foreach (var step in args.GetProperty("steps").EnumerateArray())
                    Step(step, args.GetProperty("document_id").GetString()!, ++index, null);
                if (args.TryGetProperty("capture", out var mode) && mode.ValueEquals("detail") &&
                    !AnnotationDetail(args.GetProperty("steps")[index - 1].GetProperty("operation").GetString()!))
                    throw new ArgumentException("Use capture=detail with an annotation as the last step, or use capture=target.");
            });
        yield return Op("bim_project", "get_workflow_result",
            "Inspect a workflow's measured result by report_id on this connection. Supply step (1-based) for one result. A rolled-back preview has provisional IDs. For actual commits after reconnect use get_execution_journal.",
            new() { ["report_id"] = Str(32, 32), ["step"] = Int(1, 64) }, ["report_id"]);
    }

    internal static bool CanStep(string name) => Entries.TryGetValue(name, out var entry) &&
        entry.Action == BimAction.Preview && name is not (Workflow or "delete_elements" or "delete_schedule"
            or "remove_view_from_sheet" or "load_family" or "create_project_parameter" or "edit_tag_family");

    internal static ToolSpec StepTool(string name, int index)
    {
        if (!CanStep(name))
            throw new ArgumentException($"Step {index}: choose one fixed, non-deletion BIM edit that does not stage external files or family documents.");
        return Entries[name].Tool;
    }

    // Resolve only whole $N or $N.M tokens in ID slots. Never substitute text, code or
    // general model output. Both endpoints validate each nested operation, and
    // Revit validates it again with the actual IDs before it runs.
    internal static Request Step(JsonElement step, string documentId, int index, IReadOnlyList<long[]>? results)
    {
        string name = step.GetProperty("operation").GetString()!;
        var tool = StepTool(name, index);
        var fields = StepInput(step.GetProperty("input"), index, results);
        fields.Add("document_id", documentId);
        var args = JsonSerializer.SerializeToElement(fields);
        try { tool.Validate(args); }
        catch (ArgumentException ex) { throw new ArgumentException($"Step {index} ({name}): {ex.Message}", ex); }
        return new(name, args);
    }

    internal static JsonObject StepInput(JsonElement input, int index, IReadOnlyList<long[]>? results)
    {
        if (input.EnumerateObject().Any(p => PreviewField(p.Name)))
            throw new ArgumentException($"Step {index}: set document_id, capture, capture_view_id, capture_placement_id, pixel_size and verify_snapshot_id only on the workflow.");
        JsonNode? Expand(JsonElement value, bool id = false)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var obj = new JsonObject();
                foreach (var field in value.EnumerateObject())
                    obj.Add(field.Name, Expand(field.Value, field.Name.EndsWith("_id", StringComparison.Ordinal) ||
                        field.Name.EndsWith("_ids", StringComparison.Ordinal)));
                return obj;
            }
            if (value.ValueKind == JsonValueKind.Array)
                return new JsonArray(value.EnumerateArray().Select(x => Expand(x, id)).ToArray());
            if (id && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text && text[0] == '$')
            {
                var parts = text[1..].Split('.');
                if (parts.Length > 2 || !int.TryParse(parts[0], out int stepIndex) || stepIndex < 1 ||
                    stepIndex >= index || parts[0] != stepIndex.ToString())
                    throw new ArgumentException($"Step {index}: {text} must reference an earlier step.");
                int item = 1;
                if (parts.Length == 2 && (!int.TryParse(parts[1], out item) || item <= 0 || parts[1] != item.ToString()))
                    throw new ArgumentException($"Step {index}: use $step.item with both numbers starting at 1.");
                if (results == null) return JsonValue.Create(1);
                var values = results[stepIndex - 1];
                if (item > values.Length || parts.Length == 1 && values.Length != 1)
                    throw new ArgumentException($"Step {index}: {text} needs a specific available ID. Step {stepIndex} supplied {values.Length}.");
                return JsonValue.Create(values[item - 1]);
            }
            return JsonValue.Create(value);
        }
        return Expand(input)!.AsObject();
    }
}
