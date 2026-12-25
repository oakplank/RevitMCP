using System.Text.Json;

namespace RevitMCP;

// Schema discovery is local. Each connection receives only allowed operations.
internal sealed class BimTopic
{
    private readonly Dictionary<string, ToolSpec> members;
    internal ToolSpec Spec { get; }
    internal bool Writes => members.Keys.Any(BimCatalog.Writes);

    private BimTopic(string name, string description, IEnumerable<ToolSpec> tools)
    {
        members = tools.ToDictionary(t => t.Name);
        var names = members.Keys.ToArray();
        Spec = new ToolSpec(name, description,
            JsonSerializer.Serialize(new
            {
                type = "object",
                properties = new
                {
                    operation = new { type = "string", @enum = names },
                    input = new { type = "object" },
                    help = new { type = "boolean" },
                    schemas = new { type = "boolean" }
                },
                additionalProperties = false
            }));
    }

    internal static BimTopic[] Create(IReadOnlyDictionary<string, ToolSpec> allowed, bool readOnly)
    {
        var byTopic = BimCatalog.Entries.Values.Where(e => allowed.ContainsKey(e.Tool.Name))
            .ToLookup(e => e.Topic, e => e.Tool);
        var topics = new List<BimTopic>();
        void Add(string name, string description, params string[] original)
        {
            var members = original.Select(key => allowed[key]).Concat(byTopic[name]).ToArray();
            if (members.Length != 0) topics.Add(new(name, description, members));
        }
        Add("bim_schedules", "Schedules, fields, filters, rows and placements. For instance counts use bim_elements.",
            "list_schedules", "get_schedule_info", "get_schedule_rows", "list_schedule_available_fields", "compare_schedule_fields");
        Add("bim_elements", "Filter, group and inspect elements, selection, families and warnings. Reuse result_handle for all matches across pages and tools.",
            "get_active_selection", "filter_elements", "summarize_elements", "get_element_properties", "list_family_types", "list_model_warnings");
        Add("bim_graphics", readOnly ? "Inspect view overrides, graphic precedence diagnostics and patterns." : "Graphics precedence diagnostics, element/category/subcategory overrides, patterns and temporary isolation.");
        Add("bim_views", "Views, sheets, screenshot-to-element mapping and visibility/occlusion diagnostics.", "get_active_view_info", "list_views", "list_sheets");
        Add("bim_parameters", readOnly ? "Parameter keys, values and project/shared parameter bindings." : "Inspect, update, synchronize and create project/shared parameters.");
        Add("bim_geometry", "Locations, dimensions, hosts, relationships, materials and intersections.");
        Add("bim_sheets", "Title blocks, sheet layouts, viewport alignment, revisions and PDF/DWG exports.");
        Add("bim_annotations", "Tags, dimensions, spot dimensions, text notes, detail lines, filled regions, detail components and revision clouds.");
        Add("bim_project", "Resolve names, update project info, project coordinates, worksets, phases, links, health audits, execution journal, state diffs and coordinated edits.");
        Add("bim_model", "Create levels, grids, walls, columns, beams, floors, ceilings, roofs, rooms; load families, resolve placement constraints and place instances.");
        Add("bim_materials", "Materials, shaded colors, layer assignments and face paint.");
        Add("bim_plans", "Check a house plan and match Revit types.", HouseCatalog.Check.Name, HouseCatalog.Match.Name);
        return topics.ToArray();
    }

    internal IEnumerable<ToolSpec> Members => members.Values;

    internal (ToolSpec? Tool, JsonElement Data) Resolve(JsonElement args)
    {
        var name = args.TryGetProperty("operation", out var key) ? key.GetString() : null;
        bool help = args.TryGetProperty("help", out var flag) && flag.GetBoolean();
        bool supplied = args.TryGetProperty("input", out var input);
        bool all = args.TryGetProperty("schemas", out var schemas) && schemas.GetBoolean();
        if (all && (name != null || help || supplied))
            throw new ArgumentException("Use schemas=true alone for the entire topic.");
        if (name == null || help)
        {
            if (supplied) throw new ArgumentException("Use operation and input to run a query. Omit input when asking for help.");
            if (name == null && !help && !all)
                return (null, JsonSerializer.SerializeToElement(new
                {
                    topic = Spec.Name, operations = members.Keys,
                    hint = "Use operation + help=true for one schema, or operation + input to run."
                }));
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
                operations = requested.Select(t => new { operation = t.Name, readOnly = !BimCatalog.Writes(t.Name), description = t.Description, inputSchema = t.Input })
            }));
        }
        return (members[name], supplied ? input : McpServer.Empty);
    }
}
