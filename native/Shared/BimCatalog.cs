using System.Text.Json;

namespace RevitMCP;

// Declare a fixed operation once. Both processes validate this schema. The bridge
// uses the same entry to route it, label side effects and enforce read-only mode.
internal enum BimAction { Read, Ui, Preview, Commit }

internal sealed record BimOperation(string Topic, BimAction Action, ToolSpec Tool);

internal static partial class BimCatalog
{
    internal static bool PreviewField(string name) =>
        name is "document_id" or "capture" or "capture_view_id" or "capture_placement_id" or "pixel_size";

    private static object Id => new { type = new[] { "integer", "string" }, minimum = 1, minLength = 1, maxLength = 19 };
    private static object Flag => new { type = "boolean" };
    private static object Str(int max = 256, int min = 1) => new { type = "string", minLength = min, maxLength = max };
    private static object Int(int min, int max) => new { type = "integer", minimum = min, maximum = max };
    private static object Num(double min = -1e7, double max = 1e7) => new { type = "number", minimum = min, maximum = max };
    private static object One(params string[] choices) => new { type = "string", @enum = choices };
    private static object Many(object items, int max, int min = 1) => new { type = "array", items, minItems = min, maxItems = max };
    private static object Obj(Dictionary<string, object> fields, params string[] required) =>
        new { type = "object", properties = fields, required, additionalProperties = false };

    private static Dictionary<string, object> Page() => new()
    {
        ["limit"] = Int(1, 500), ["offset"] = Int(0, int.MaxValue)
    };

    private static Dictionary<string, object> Targets(bool page = false)
    {
        var fields = page ? Page() : [];
        fields.Add("element_ids", Many(Id, 5000));
        fields.Add("result_handle", Str(64));
        fields.Add("use_active_selection", Flag);
        return fields;
    }

    internal static void CheckTargets(JsonElement input)
    {
        if (new[] { "element_ids", "result_handle", "use_active_selection" }.Count(k => input.TryGetProperty(k, out _)) != 1
            || (input.TryGetProperty("use_active_selection", out var use) && !use.GetBoolean()))
            throw new ArgumentException("Supply exactly one of element_ids, result_handle or use_active_selection=true.");
    }

    private static BimOperation Op(string topic, string name, string description,
        Dictionary<string, object> fields, string[]? required = null, BimAction action = BimAction.Read,
        Action<JsonElement>? check = null)
    {
        required ??= [];
        if (action is BimAction.Ui or BimAction.Preview)
        {
            fields.Add("document_id", Str(64));
            required = [.. required, "document_id"];
        }
        if (action == BimAction.Preview)
        {
            fields.Add("capture", One("none", "active", "3d", "both", "target", "compare"));
            fields.Add("capture_view_id", Id);
            fields.Add("capture_placement_id", Id);
            var validate = check;
            check = args =>
            {
                validate?.Invoke(args);
                if (args.TryGetProperty("capture_view_id", out _) &&
                    (!args.TryGetProperty("capture", out var kind) || kind.GetString() is not ("target" or "compare")))
                    throw new ArgumentException("Use capture_view_id with capture=target or compare.");
                if (args.TryGetProperty("capture_placement_id", out _) &&
                    (!args.TryGetProperty("capture_view_id", out _) || !args.GetProperty("capture").ValueEquals("compare")))
                    throw new ArgumentException("Use capture_placement_id with capture=compare and the sheet's capture_view_id.");
            };
            fields.Add("pixel_size", Int(256, 2048));
            description += " Preview rolls back. Inspect the result, then use commit_bim_edit with the token.";
        }
        return new(topic, action, new(name, description, JsonSerializer.Serialize(Obj(fields, required)), check));
    }

    private static IEnumerable<BimOperation> Operations()
    {
        yield return Op("", "commit_bim_edit", "Keep one reviewed BIM preview as a single Undo step. Use its exact document_id and preview_token. Never replay a lost commit.",
            new() { ["document_id"] = Str(64), ["preview_token"] = Str(48, 48) }, ["document_id", "preview_token"], BimAction.Commit);
        foreach (var op in Graphics()) yield return op;
        foreach (var op in ParameterTools()) yield return op;
        foreach (var op in ElementTools()) yield return op;
        foreach (var op in GeometryTools()) yield return op;
        foreach (var op in ScheduleTools()) yield return op;
        foreach (var op in ViewTools()) yield return op;
        foreach (var op in SheetTools()) yield return op;
        foreach (var op in AnnotationTools()) yield return op;
        foreach (var op in Workflows()) yield return op;
        foreach (var op in ProjectTools()) yield return op;
        foreach (var op in Modeling()) yield return op;
        foreach (var op in MaterialTools()) yield return op;
        foreach (var op in VisualTools()) yield return op;
        foreach (var op in GraphicsDiagnostics()) yield return op;
        foreach (var op in ExecutionTools()) yield return op;
        foreach (var op in DocumentationTools()) yield return op;
        foreach (var op in FamilyTools()) yield return op;
        foreach (var op in ProWorkflowTools()) yield return op;
        const string elements = "bim_elements";
        yield return Op(elements, "store_elements", "Keep a snapshot of IDs from an explicit list or selection. The handle belongs to this connection and document.",
            Targets(true), check: CheckTargets);
        yield return Op(elements, "list_stored_elements", "List this connection's last 12 sets. Use get_element_properties with a result_handle to page through members.", new());
        var active = ViewFields(Page());
        active.Add("category_names", Many(Str(), 50));
        active.Add("store", Flag);
        active.Add("parameter_names", Many(Str(), 50));
        yield return Op(elements, "get_active_view_elements", "Read instances in the active view or a specified view. Set store=true to retain all matches, including later pages.", active);
        var filter = Page();
        filter.Add("result_handle", Str(64));
        filter.Add("parameter_name", Str());
        filter.Add("operator", One("equals", "not_equals", "contains", "starts_with", "ends_with", "blank", "missing", "populated", "ambiguous"));
        filter.Add("values", Many(Str(2048), 100));
        filter.Add("case_sensitive", Flag);
        yield return Op(elements, "filter_stored_elements_by_parameter",
            "Make a new set using displayed parameter values. Default equals any value, case-insensitive. not_equals excludes blanks, missing and ambiguous parameters.",
            filter, ["result_handle", "parameter_name"]);
    }

    // Only the bridge process can bind a commit to a document chosen at launch.
    // No client schema accepts an automatic flag, a script or a changed payload here.
    internal static ToolSpec AutomaticCommit { get; } = new("commit_bim_edit_in_document", "",
        JsonSerializer.Serialize(Obj(new() { ["document_id"] = Str(64), ["preview_token"] = Str(48, 48), ["auto_document_id"] = Str(64) },
            "document_id", "preview_token", "auto_document_id")));

    internal static IReadOnlyDictionary<string, BimOperation> Entries { get; } = Operations().ToDictionary(e => e.Tool.Name);
    internal static bool Writes(string name) => Entries.TryGetValue(name, out var e) && e.Action != BimAction.Read;
}
