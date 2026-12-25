using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static Dictionary<string, object> ViewFields(Dictionary<string, object>? fields = null)
    {
        fields ??= [];
        fields.Add("view_id", Id);
        fields.Add("view_name", Str());
        return fields;
    }

    private static Dictionary<string, object> GraphicChanges(Dictionary<string, object>? target = null)
    {
        var graphics = ViewFields(target);
        foreach (var color in new[] { "color", "projection_color", "cut_color" })
            graphics.Add(color, Str(7));
        var pattern = new { type = new[] { "integer", "string" }, minLength = 1, maxLength = 19 };
        graphics.Add("projection_pattern_id", pattern);
        graphics.Add("cut_pattern_id", pattern);
        foreach (string fill in new[] { "surface_fill", "cut_fill", "surface_background", "cut_background" })
        {
            graphics.Add(fill + "_id", pattern);
            graphics.Add(fill + "_color", Str(7));
            graphics.Add(fill + "_visible", Flag);
        }
        var weight = new { type = new[] { "integer", "string" }, minimum = 1, maximum = 16, minLength = 7, maxLength = 7, description = "1 to 16 or default" };
        graphics.Add("projection_weight", weight);
        graphics.Add("cut_weight", weight);
        graphics.Add("transparency", Int(0, 100));
        graphics.Add("halftone", Flag);
        graphics.Add("reset", Flag);
        graphics.Add("replace_previous", new { type = "boolean", description = "Allow a later workflow step to replace earlier override fields on the same targets." });
        return graphics;
    }

    private static IEnumerable<BimOperation> Graphics()
    {
        const string topic = "bim_graphics";
        yield return Op(topic, "get_element_graphics",
            "Inspect per-element line, fill, halftone and transparency overrides and category settings in a view. Use IDs, a handle or selection. Defaults to the active view.",
            ViewFields(Targets(true)), check: CheckTargets);
        const string checkView = " No token if Revit lists none of the targets in the final view. Use allow_empty_view=true only to prepare settings for later.";
        var graphics = GraphicChanges(Targets());
        graphics.Add("allow_empty_view", Flag);
        yield return Op(topic, "override_element_graphics",
            "Change only supplied overrides in one view. verified counts saved settings. in_view_count counts view candidates before crop and occlusion checks. color sets both line colors. Use #RRGGBB or default for lines. Use line or Drafting fill IDs from list_graphic_patterns, solid or default. A fill or background color alone sets a solid pattern. Use the corresponding ID with keep to change only its color. Use default to clear a line weight or fill ID. reset=true clears all overrides before applying the new fields. Use IDs, a handle or selection. A reset alone needs no visible target." + checkView,
            graphics, action: BimAction.Preview, check: CheckTargets);
        var visibility = ViewFields(Targets());
        visibility.Add("hidden", Flag);
        yield return Op(topic, "set_element_visibility",
            "Hide or unhide just these elements in one view. This changes individual overrides. Category and filter controls still apply.",
            visibility, ["hidden"], BimAction.Preview, CheckTargets);
        var read = ViewFields(Page());
        read.Add("category_names", Many(Str(), 100));
        read.Add("name_contains", Str());
        read.Add("parent_category_name", Str());
        yield return Op(topic, "get_category_graphics",
            "Read view category visibility, object style colors and overrides. Give parent_category_name instead of category_names to list subcategory IDs. Use OST_ keys or exact local names.",
            read);
        var category = GraphicChanges();
        category.Add("hidden", Flag);
        category.Add("category_names", Many(Str(), 100));
        yield return Op(topic, "set_category_graphics",
            "Set category visibility or graphic overrides in this view. Color affects outlines. Other fields match override_element_graphics.",
            category, ["category_names"], BimAction.Preview);
        var filters = ViewFields(Page());
        filters.Add("project", Flag);
        filters.Add("filter_id", Id);
        filters.Add("name_contains", Str());
        yield return Op(topic, "list_view_filters",
            "Read ordered filters and graphic overrides in a view. Use project=true for all project filter names, or filter_id alone to inspect a definition, Revit rules and current project matches.", filters);
        var fields = Page();
        fields.Add("category_names", Many(Str(), 32));
        fields.Add("name_contains", Str());
        yield return Op(topic, "list_filter_parameters",
            "Find parameter keys that Revit accepts in a rule-based view filter across all supplied categories. A readable field can be unavailable for filtering.",
            fields, ["category_names"]);
        var rule = Obj(new()
        {
            ["parameter_name"] = Str(), ["operator"] = One("equals", "not_equals", "contains", "starts_with", "ends_with",
                "not_contains", "not_starts_with", "not_ends_with",
                "gt", "gte", "lt", "lte", "has_value", "has_no_value"),
            ["value"] = Value, ["element_id"] = NonnegativeId, ["unit"] = Units
        }, "parameter_name", "operator");
        yield return Op(topic, "create_parameter_filter",
            "Create a rule-based Revit view filter that updates with parameter changes. Use built-in parameter keys, a shared GUID or id:number. " +
            "Check list_filter_parameters for common fields. match defaults to all. Supply a value and unit for measurements, element_id for references, neither for has_value and has_no_value. " +
            "Native has_no_value can exclude empty strings. Negated text rules can include unset fields. expected_count checks matching host instances across the project. Attach and style it with set_view_filter using filter_id $1 in a workflow.",
            new()
            {
                ["filter_name"] = Str(), ["category_names"] = Many(Str(), 32), ["match"] = One("all", "any"),
                ["rules"] = Many(rule, 16), ["expected_count"] = Int(0, int.MaxValue)
            }, ["filter_name", "category_names", "rules"], BimAction.Preview, args =>
            {
                foreach (var field in args.GetProperty("rules").EnumerateArray())
                {
                    string? op = field.GetProperty("operator").GetString();
                    bool value = field.TryGetProperty("value", out _), id = field.TryGetProperty("element_id", out _);
                    if (op is "has_value" or "has_no_value")
                    {
                        if (value || id || field.TryGetProperty("unit", out _))
                            throw new ArgumentException($"{op} takes no value, element_id or unit.");
                    }
                    else if (value == id) throw new ArgumentException("Supply one value or element_id per filter condition.");
                    else if (id && (op is not ("equals" or "not_equals") || field.TryGetProperty("unit", out _)))
                        throw new ArgumentException("Use equals or not_equals without a unit for a reference.");
                }
            });
        var create = ViewFields(Targets());
        create.Add("filter_name", Str());
        create.Add("apply_to_view", Flag);
        create.Add("allow_empty_view", Flag);
        yield return Op(topic, "create_selection_filter", "Save an element set as a named Revit selection filter. Set apply_to_view=true to attach it to one view. Check in_view_count and outside_view_count. Inspect the drawing to confirm visibility. For a visible, enabled attachment only." + checkView,
            create, ["filter_name"], BimAction.Preview, CheckTargets);
        var filter = GraphicChanges();
        filter.Add("filter_id", Id);
        filter.Add("allow_empty_view", Flag);
        filter.Add("visible", Flag);
        filter.Add("enabled", Flag);
        filter.Add("remove", Flag);
        yield return Op(topic, "set_view_filter",
            "Attach a selection or parameter filter, edit just this view's overrides or use remove=true alone to detach it. Set projection_pattern_id or cut_pattern_id from list_graphic_patterns, solid or default. Fill and background fields match override_element_graphics. Does not delete the filter or change its rules. For visible, enabled selection filters only." + checkView,
            filter, ["filter_id"], BimAction.Preview);
        var isolate = ViewFields(Targets());
        isolate.Add("clear_existing", Flag);
        yield return Op(topic, "isolate_elements_in_view",
            "Temporarily isolate targets in one view. Refuses an empty view selection. To replace existing temporary visibility, explicitly set clear_existing=true.",
            isolate, action: BimAction.Preview, check: CheckTargets);
        yield return Op(topic, "clear_temporary_isolate",
            "Restore visibility by disabling Temporary Hide/Isolate only.", ViewFields(), action: BimAction.Preview);
        var select = Targets();
        select.Add("focus", Flag);
        yield return Op("bim_elements", "select_elements_by_id",
            "Change the live selection immediately. Accepts element_ids, result_handle or use_active_selection. focus=true zooms. Returns selection_matches and the actual count. Over 20 selected IDs, returns a sample and a handle when available.",
            select, action: BimAction.Ui, check: CheckTargets);
    }
}
