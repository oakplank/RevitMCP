using System.Text.Json;

namespace RevitMCP;

// Keep discovery local and stateless. Each topic can dispatch only its declared
// read operations. The original ToolSpec still validates every operation.
internal sealed class BimTopic
{
    private readonly Dictionary<string, ToolSpec> members;
    internal ToolSpec Spec { get; }

    private BimTopic(Dictionary<string, ToolSpec> reads, string name, string description, params string[] names)
    {
        members = names.ToDictionary(n => n, n => reads[n]);
        Spec = new ToolSpec(name, description + " Use help=true for an index, operation + help=true for its schema, operation + input to run, or {} for all schemas.",
            JsonSerializer.Serialize(new
            {
                type = "object",
                properties = new
                {
                    operation = new { type = "string", @enum = names },
                    input = new { type = "object" },
                    help = new { type = "boolean" }
                },
                additionalProperties = false
            }));
    }

    internal static BimTopic[] Create()
    {
        var reads = ModelCatalog.Tools.Append(HouseCatalog.Check).Append(HouseCatalog.Match)
            .ToDictionary(t => t.Name);
        return
        [
            new(reads, "bim_schedules", "Read schedules, filters, rows and placements. Find and compare fields. For instance counts use bim_elements.",
                "list_schedules", "get_schedule_info", "get_schedule_rows", "list_schedule_available_fields", "compare_schedule_fields"),
            new(reads, "bim_elements", "Inspect model elements, selection, parameters, rooms, family types and warnings. Count by level, type or parameter. Filter by value, blank, missing or ambiguous.",
                "get_active_selection", "filter_elements", "summarize_elements", "get_element_properties", "list_family_types", "list_model_warnings"),
            new(reads, "bim_views", "Find sheets, placed views and schedules, and the current view.",
                "get_active_view_info", "list_views", "list_sheets"),
            new(reads, "bim_plans", "Validate a house drawing and find matching Revit types. No model changes.",
                HouseCatalog.Check.Name, HouseCatalog.Match.Name)
        ];
    }

    internal IEnumerable<ToolSpec> Members => members.Values;

    internal (ToolSpec? Tool, JsonElement Data) Resolve(JsonElement args)
    {
        var name = args.TryGetProperty("operation", out var key) ? key.GetString() : null;
        bool help = args.TryGetProperty("help", out var flag) && flag.GetBoolean();
        bool supplied = args.TryGetProperty("input", out var input);
        if (name == null || help)
        {
            if (supplied) throw new ArgumentException("Use operation and input to run a query. Omit input when asking for help.");
            if (name == null && help)
            {
                // Derive the index from the same schemas we validate. No model call or session state.
                return (null, JsonSerializer.SerializeToElement(new
                {
                    topic = Spec.Name,
                    operations = Members.Select(t => new
                    {
                        operation = t.Name,
                        required = t.Input.TryGetProperty("required", out var fields)
                            ? fields.EnumerateArray().Select(f => f.GetString()).ToArray() : [],
                        inputs = t.Input.GetProperty("properties").EnumerateObject().Select(p => p.Name)
                    })
                }));
            }
            var requested = name == null ? Members : [members[name]];
            return (null, JsonSerializer.SerializeToElement(new
            {
                topic = Spec.Name,
                operations = requested.Select(t => new { operation = t.Name, description = t.Description, inputSchema = t.Input })
            }));
        }
        var tool = members[name];
        if (!supplied) input = McpServer.Empty;
        try { tool.Validate(input); }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"{name}: {ex.Message} Call {Spec.Name} with operation={name} and help=true for its input schema.");
        }
        return (tool, input);
    }
}
