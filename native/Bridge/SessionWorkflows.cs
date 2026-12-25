using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RevitMCP;

// Remember typed inputs only when a successful commit matches this bridge's
// own preview. Never turn a model value or a C# result into an instruction.
internal sealed class SessionWorkflows
{
    internal static readonly ToolSpec Prepare = new("prepare_workflow",
        "Repeat a committed edit or workflow as a reusable template, workflow.name on this connection. Pass its receipt_id and a new lowercase name. Project targets become required inputs. Existing named views, sheets, title blocks and worksets use IDs unless you explicitly bind the name. New names become optional inputs with the committed value as default. Equal values share one input. Use parameters (1-based step, field, name) to add or rename inputs. Use find_revit_tools field=library to export. To free one of eight slots, pass retire_name (e.g. floor_plan) to remove a session template when adding a new one.",
        """
        {"type":"object","properties":{
          "receipt_id":{"type":"string","minLength":32,"maxLength":32},
          "name":{"type":"string","minLength":1,"maxLength":48},
          "include_library":{"type":"boolean"},
          "retire_name":{"type":"string","minLength":1,"maxLength":48},
          "parameters":{"type":"array","maxItems":128,"items":{"type":"object","properties":{
            "step":{"type":"integer","minimum":1,"maximum":64},
            "field":{"type":"string","minLength":1,"maxLength":128},
            "name":{"type":"string","minLength":1,"maxLength":48}
          },"required":["step","field","name"],"additionalProperties":false}}
        },"required":["receipt_id","name"],"additionalProperties":false}
        """);

    private const int Keep = 8, Shown = 400, ShownSteps = 2048, ShownOptional = 12;
    // The commit used these names. Revit refuses most of them a second time.
    private static readonly HashSet<string> Names = ["name", "new_name", "new_type_name", "schedule_name", "filter_name", "sheet_number", "sheet_name", "title_on_sheet"];
    // These edits use the active view if neither view_id nor view_name is given.
    private static readonly HashSet<string> ActiveView = ["override_element_graphics", "set_element_visibility", "set_category_graphics",
        "set_subcategory_graphics", "set_view_filter", "isolate_elements_in_view", "clear_temporary_isolate", "tag_elements_by_id", "tag_all_in_view",
        "tag_rooms", "create_dimension", "create_text_note", "draw_detail_lines", "create_revision_cloud", "create_filled_region",
        "place_detail_components", "create_spot_dimension", "fit_view_crop"];
    private static readonly Regex Selector = new(@"^id:\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly List<(string Id, Request Request)> jobs = [], previews = [], commits = [];

    private static void Store(List<(string Id, Request Request)> items, string key, Request request)
    {
        if (items.Count >= Keep) items.RemoveAt(0);
        items.Add((key, request));
    }

    private static Request? Take(List<(string Id, Request Request)> items, JsonElement id)
    {
        int index = items.FindIndex(p => id.ValueEquals(p.Id));
        if (index < 0) return null;
        var request = items[index].Request;
        items.RemoveAt(index);
        return request;
    }

    // Called under the bridge's call semaphore, before response paging.
    internal void Observe(Request request, JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || result.TryGetProperty("is_error", out _)) return;
        if (request.Name == BimCatalog.Job.Name)
        {
            if (!request.Arguments.GetProperty("action").ValueEquals("result") || result.TryGetProperty("job_id", out _) ||
                Take(jobs, request.Arguments.GetProperty("job_id")) is not { } original) return;
            request = original;
        }
        bool commit = request.Name == "commit_bim_edit" || request.Name == BimCatalog.AutomaticCommit.Name;
        if (!commit && request.Name != BimCatalog.Workflow && !BimCatalog.CanStep(request.Name)) return;
        if (result.TryGetProperty("job_id", out var job) && job.ValueKind == JsonValueKind.String)
        {
            Store(jobs, job.GetString()!, request);
            return;
        }
        if (!result.TryGetProperty("transaction", out var transaction) || transaction.ValueKind != JsonValueKind.String ||
            !result.TryGetProperty("document_id", out var doc) || doc.ValueKind != JsonValueKind.String || !doc.ValueEquals(request.Arguments.GetProperty("document_id").GetString()))
            return;
        if (!commit && transaction.ValueEquals("RolledBack") && result.TryGetProperty("preview_token", out var token)
            && token.ValueKind == JsonValueKind.String)
            Store(previews, token.GetString()!, request);
        if (commit && transaction.ValueEquals("Committed") && result.TryGetProperty("receipt_id", out var id)
            && id.ValueKind == JsonValueKind.String && Take(previews, request.Arguments.GetProperty("preview_token")) is { } prior
            && doc.ValueEquals(prior.Arguments.GetProperty("document_id").GetString())
            && result.TryGetProperty("operation", out var operation) && operation.ValueKind == JsonValueKind.String && operation.ValueEquals(prior.Name))
            Store(commits, id.GetString()!, prior);
    }

    private sealed record Slot(int Step, string Field, JsonElement? Was, string Schema, bool Required, JsonObject Node, string? FromName) { internal string? Key; }

    internal (SavedWorkflow Workflow, JsonElement Reply) PrepareFrom(JsonElement args)
    {
        var name = SavedWorkflow.Identifier(args.GetProperty("name").GetString()!);
        var request = commits.Find(p => args.GetProperty("receipt_id").ValueEquals(p.Id)).Request ?? throw new ArgumentException(
            "No template source for this receipt. Use one of this connection's last 8 commits of a typed edit or workflow. Deletions, family loads, C# and house builds do not qualify. After a deferred commit read revit_job action=result first. Never repeat a commit to recover a template.");
        var chosen = new Dictionary<(int, string), string>();
        if (args.TryGetProperty("parameters", out var bindings))
            foreach (var binding in bindings.EnumerateArray())
                if (!chosen.TryAdd((binding.GetProperty("step").GetInt32(), binding.GetProperty("field").GetString()!),
                    SavedWorkflow.Identifier(binding.GetProperty("name").GetString()!))) throw new ArgumentException("A field can have only one input.");
        var reserved = chosen.Values.ToHashSet();
        (string Operation, JsonElement Input)[] source = request.Name != BimCatalog.Workflow ? [(request.Name, request.Arguments)] :
            request.Arguments.GetProperty("steps").EnumerateArray().Select(s => (s.GetProperty("operation").GetString()!, s.GetProperty("input"))).ToArray();

        var slots = new List<Slot>();
        int constants = 0;
        var steps = new List<object>();
        for (int number = 1; number <= source.Length; number++)
        {
            var (operation, input) = source[number - 1];
            var schema = BimCatalog.StepTool(operation, number).Input.GetProperty("properties");
            bool Has(string field) => input.TryGetProperty(field, out _);
            // Attachment requires a target view. A detached filter forbids it.
            if (operation == "create_selection_filter" && chosen.ContainsKey((number, "apply_to_view")))
                throw new ArgumentException("Keep apply_to_view fixed. Set the view as an input for attached filters.");
            if (chosen.ContainsKey((number, "use_active_selection")))
                throw new ArgumentException("Use element_ids or result_handle instead of parameterizing the active selection.");
            var fixedInput = new JsonObject();
            steps.Add(new { operation, input = fixedInput });

            JsonObject Lift(string path, JsonElement type, JsonElement? was, bool keepDefault = false, string? fromName = null)
            {
                chosen.Remove((number, path), out var key);
                var node = new JsonObject();
                if (keepDefault)
                {
                    node["default"] = JsonValue.Create(was!.Value);
                    constants++;
                }
                var slot = new Slot(number, path, was, type.GetRawText(), !keepDefault, node, fromName) { Key = key };
                slots.Add(slot);
                return node;
            }

            // A mixed field such as view placements can combine a reference to
            // an earlier step ($1) with a project ID. Preserve the relationship
            // and the layout. Only the project reference needs a new value.
            JsonNode? Mixed(string path, string field, JsonElement value, JsonElement type)
            {
                if (value.ValueKind == JsonValueKind.Array)
                {
                    var array = new JsonArray();
                    foreach (var item in value.EnumerateArray())
                        array.Add(Mixed($"{path}[{array.Count}]", field, item, type.GetProperty("items")));
                    return array;
                }
                if (value.ValueKind == JsonValueKind.Object)
                {
                    var obj = new JsonObject();
                    foreach (var p in value.EnumerateObject())
                    {
                        var fieldName = TargetId(p.Name) ?? p.Name;
                        string key = $"{path}.{fieldName}";
                        var child = type.GetProperty("properties").GetProperty(fieldName);
                        obj[fieldName] = fieldName != p.Name ? Lift(key, child, p.Value, fromName: p.Name) :
                            LooseId(value, p) ? Lift(key, child, p.Value) : Mixed(key, p.Name, p.Value, child);
                    }
                    return obj;
                }
                if (Reference(field, value)) return Lift(path, type, value);
                constants++;
                return JsonValue.Create(value);
            }

            foreach (var field in input.EnumerateObject())
            {
                string key = field.Name;
                if (BimCatalog.PreviewField(key) || Selection(field)) continue;
                var value = field.Value;
                var type = schema.GetProperty(key);
                bool named = chosen.ContainsKey((number, key));
                bool reference = Reference(key, value) || LooseId(input, field) || key is "expected_count" or "allow_empty_crop";
                // Several views can share a name. Reuse by ID unless the caller
                // explicitly asks for a name. Keep named and numeric sources distinct.
                if (!named && TargetId(key) is { } id)
                    fixedInput[id] = Lift(id, schema.GetProperty(id), value, fromName: key);
                else if (reference && !named && (key is "rules" or "placements" or "view_range" || Relative(key, value)))
                    fixedInput[key] = Mixed(key, key, value, type);
                else if (named || reference || operation == "update_project_info")
                    fixedInput[key] = Lift(key, type, value);
                else if (Names.Contains(key))
                    fixedInput[key] = Lift(key, type, value, keepDefault: true);
                else
                {
                    fixedInput[key] = JsonNode.Parse(value.GetRawText());
                    constants++;
                }
            }

            // Never let a later active selection or view silently change the target.
            void Required(string key) => fixedInput[key] = Lift(key, schema.GetProperty(key), null);
            if (input.EnumerateObject().Any(Selection) && !chosen.ContainsKey((number, "result_handle"))) Required("element_ids");
            bool usesView = ActiveView.Contains(operation) || operation == "create_selection_filter" &&
                input.TryGetProperty("apply_to_view", out var attach) && attach.GetBoolean();
            if (usesView && !Has("view_id") && !Has("view_name") && !chosen.ContainsKey((number, "view_name"))) Required("view_id");
            foreach (var (_, field) in chosen.Keys.Where(k => k.Item1 == number).ToArray())
                if (!Has(field) && !BimCatalog.PreviewField(field) && schema.TryGetProperty(field, out _)) Required(field);
        }
        if (chosen.Count != 0) throw new ArgumentException("Choose top-level step input fields for each parameter.");
        if (steps.Count == 1 && constants == 0)
            throw new ArgumentException($"Every field of this edit depends on the project. Call {source[0].Operation} directly.");

        // Equal values may share an input only when the key and schema agree.
        foreach (var field in slots.Where(s => s.Key == null).GroupBy(s => s.Field))
        {
            var values = field.GroupBy(s => (s.Was?.GetRawText(), s.Schema, s.Required, s.FromName)).ToArray();
            foreach (var same in values)
            {
                string stem = field.Key.Replace('[', '_').Replace("]", "").Replace('.', '_');
                string key = values.Length == 1 && !reserved.Contains(stem) ? stem : $"step{same.First().Step}_{stem}";
                if (key.Length > 48) key = $"input_{slots.IndexOf(same.First()) + 1}";
                if (!reserved.Add(key)) throw new ArgumentException($"Provide a distinct name for step {same.First().Step} field {field.Key}.");
                foreach (var slot in same) slot.Key = key;
            }
        }
        foreach (var slot in slots) slot.Node["$input"] = slot.Key;

        bool guarded = request.Arguments.TryGetProperty("verify_snapshot_id", out _);
        var fixedSteps = JsonSerializer.SerializeToElement(steps);
        var workflow = new SavedWorkflow(name, fixedSteps, guarded);
        if (JsonSerializer.SerializeToUtf8Bytes(workflow.Library).Length > Protocol.RequestLimit)
            throw new ArgumentException("The generated library exceeds 512 KiB. Make large fields inputs.");
        bool export = args.TryGetProperty("include_library", out var show) && show.GetBoolean();
        var rows = slots.GroupBy(s => (s.Key, s.Field, s.Was?.GetRawText(), s.Required, s.FromName)).ToArray();
        var merged = slots.Where(s => s.Was != null).GroupBy(s => s.Key).Where(g => g.Select(s => s.Was!.Value.GetRawText()).Distinct().Count() > 1).Select(g => g.Key).ToHashSet();
        int hidden = Math.Max(0, rows.Count(g => !g.Key.Required) - ShownOptional), listed = 0;
        var reply = new Dictionary<string, object>
        {
            ["tool"] = "revit_preview", ["operation"] = workflow.Spec.Name, ["scope"] = "connection",
            ["required"] = workflow.Spec.Input.GetProperty("required"),
            ["parameters"] = rows.Where(g => g.Key.Required || listed++ < ShownOptional).Select(g =>
            {
                var row = new Dictionary<string, object> { ["name"] = g.Key.Key!, ["step"] = g.First().Step, ["field"] = g.Key.Field };
                if (g.Count() > 1) row["uses"] = g.Count();
                if (merged.Contains(g.Key.Key)) row["differs"] = "This input replaces different committed values.";
                if (g.Key.FromName != null) row["source"] = g.Key.FromName;
                else if (g.First().Was == null) row["source"] = "implicit or omitted field";
                else if (!g.Key.Required && g.First().Was is { } initial && initial.GetRawText().Length <= Shown) row["default"] = initial;
                return row;
            }).ToArray(),
            ["review"] = "Check the fixed values. Supply required inputs for the target project. Omitted names keep their default, so change them in the same project. Always inspect the new preview."
        };
        if (fixedSteps.GetRawText().Length <= ShownSteps) reply["steps"] = fixedSteps;
        else reply["review"] = "Check fixed values with find_revit_tools field=steps. Supply required inputs for the target project. Omitted names keep their default, so change them in the same project. Always inspect the new preview.";
        if (args.TryGetProperty("retire_name", out var retired)) reply["retired"] = "workflow." + retired.GetString();
        if (hidden != 0) reply["more_optional"] = hidden;
        if (export) reply["library"] = workflow.Library;
        return (workflow, JsonSerializer.SerializeToElement(reply));
    }

    private static string? TargetId(string field) =>
        field is "view_name" or "target_sheet_name" or "titleblock_name" or "workset_name" ? field[..^4] + "id" : null;

    private static bool Selection(JsonProperty p) => p.Name == "use_active_selection" && p.Value.ValueKind == JsonValueKind.True;
    private static bool IdField(string name) => name.EndsWith("_id", StringComparison.Ordinal) || name.EndsWith("_ids", StringComparison.Ordinal);

    private static bool Relative(string name, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(p => Relative(p.Name, p.Value)),
        JsonValueKind.Array => value.EnumerateArray().Any(item => Relative(name, item)),
        _ => IdField(name) && value.ValueKind == JsonValueKind.String && value.GetString() is ['$', ..]
    };

    // Anything that identifies one object of one project. Negative IDs are Revit
    // built-ins or "none", and $1 stays relative to this workflow.
    internal static bool Reference(string name, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(p => Reference(p.Name, p.Value) || LooseId(value, p)),
        JsonValueKind.Array => value.EnumerateArray().Any(item => Reference(name, item)),
        JsonValueKind.String when name is "projection_pattern_id" or "cut_pattern_id" &&
            value.GetString() is "solid" or "default" => false,
        JsonValueKind.String when name is "surface_fill_id" or "cut_fill_id" or "surface_background_id" or "cut_background_id" &&
            value.GetString() is "solid" or "default" or "keep" => false,
        JsonValueKind.String when Selector.IsMatch(value.GetString()!) => true,
        _ when name.EndsWith("_handle", StringComparison.Ordinal) || name is "stable_reference" or "stable_references" or "host_face" || TargetId(name) != null => true,
        _ when IdField(name) => value.ValueKind == JsonValueKind.String ? value.GetString() is not ['$' or '-', ..] : value.GetRawText()[0] != '-',
        _ => false
    };

    // Element ID parameters take a plain integer and no unit. 0 and 1 are Yes/No.
    private static bool LooseId(JsonElement owner, JsonProperty p)
    {
        if (p.Name == "new_value" && !owner.TryGetProperty("unit", out _))
            return p.Value.ValueKind == JsonValueKind.String
                ? long.TryParse(p.Value.GetString(), System.Globalization.NumberStyles.None, null, out long id) && id > 0
                : p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out long n) && n > 1;
        if (p.Value.ValueKind != JsonValueKind.Number) return false;
        // Workset rules carry a project-specific number in value, including 0 and 1.
        if (p.Name != "value" || !owner.TryGetProperty("parameter_name", out var key)) return false;
        var name = key.GetString()?.Trim();
        return name is "ELEM_PARTITION_PARAM" or "-1002053" || string.Equals(name, "id:-1002053", StringComparison.OrdinalIgnoreCase);
    }
}
