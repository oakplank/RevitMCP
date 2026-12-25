using System.Text.Json;

namespace RevitMCP;

// Access is decided before choosing how to expose tools. Every route ends at
// the original specification, including its argument checks and side effects.
internal sealed class ToolCatalog
{
    private readonly Dictionary<string, BimTopic> topics = new();
    private readonly ToolDiscovery? discovery;
    internal IReadOnlyDictionary<string, ToolSpec> Tools { get; }
    internal IEnumerable<ToolSpec> Listings { get; }

    internal ToolCatalog(ToolMode mode, AccessMode access, int deferAfter, IReadOnlyDictionary<string, SavedWorkflow>? workflows)
    {
        bool readOnly = access == AccessMode.ReadOnly;
        var specs = ModelCatalog.Tools.Append(ApiReference.Spec).Append(HouseCatalog.Check).Append(HouseCatalog.Match)
            .Concat(BimCatalog.Entries.Values.Where(t => !readOnly || t.Action == BimAction.Read).Select(t => t.Tool));
        if (deferAfter != 0) specs = specs.Append(BimCatalog.Job);
        if (access == AccessMode.Code) specs = specs.Concat(ScriptCatalog.Tools);
        if (!readOnly) specs = specs.Append(HouseCatalog.Build);

        if (mode != ToolMode.Discover) specs = specs.Append(ResultPages.Spec);
        var allowed = specs.ToDictionary(t => t.Name);
        if (mode == ToolMode.Direct) { Tools = allowed; Listings = Tools.Values; return; }

        var groups = BimTopic.Create(allowed, readOnly);
        if (mode == ToolMode.Discover)
        {
            discovery = new ToolDiscovery(allowed, groups, readOnly ? null : workflows);
            Tools = discovery.Tools.ToDictionary(t => t.Name);
            Listings = Tools.Values.Select(ToolDiscovery.Listing).ToArray();
            return;
        }

        topics = groups.ToDictionary(t => t.Spec.Name);
        Tools = allowed.Values.Except(groups.SelectMany(t => t.Members))
            .Concat(groups.Select(t => t.Spec)).ToDictionary(t => t.Name);
        Listings = Tools.Values;
    }

    internal static bool HasSideEffects(string name) => name is "execute_revit_code" or "build_house" ||
        BimCatalog.Writes(name) || ToolDiscovery.Writes(name);

    internal bool Writes(string name) => HasSideEffects(name) ||
        (topics.TryGetValue(name, out var topic) && topic.Writes);

    internal (ToolSpec? Tool, JsonElement Data) Resolve(ToolSpec tool, JsonElement args)
    {
        // Route token mistakes back to the originating tool before the generic length check.
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("preview_token", out var token) &&
            token.ValueKind == JsonValueKind.String)
        {
            if (tool.Name == "commit_bim_edit" && token.GetString()!.Length == 64)
                throw new ArgumentException("Use mode=commit on the original build_house or execute_revit_code tool for this token.");
            if (tool.Name is "build_house" or "execute_revit_code" && token.GetString()!.Length == 48)
                throw new ArgumentException("Use commit_bim_edit with the original document_id for this BIM preview token.");
        }
        if (discovery != null && tool.Name is "revit_read" or "revit_preview" or "revit_action" &&
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty("operation", out _) &&
            args.EnumerateObject().Any(p => p.Name is not ("input" or "operation")))
            throw new ArgumentException("Put operation fields inside input. Only operation and input belong at the top level.");
        tool.Validate(args);
        if (discovery != null) return discovery.Resolve(tool, args);
        if (topics.TryGetValue(tool.Name, out var topic)) return topic.Resolve(args);
        return (tool, args);
    }

    internal void Register(SavedWorkflow workflow, string receipt, string? retireName) => discovery!.Register(workflow, receipt, retireName);

    internal string UnknownTool(string? name)
    {
        if (name != null && discovery?.RouteHint(name) is string hint) return hint;
        foreach (var topic in topics.Values)
            if (topic.Members.Any(t => t.Name == name))
                return $"Use {topic.Spec.Name} with operation={name} and input. For its schema use operation={name} and help=true.";
        return "Unknown or disabled tool.";
    }

    internal string Hint(string route, string operation) => discovery != null
        ? $"Call find_revit_tools with operation={operation} for its input schema."
        : $"Call {route} with operation={operation} and help=true for its input schema.";
}
