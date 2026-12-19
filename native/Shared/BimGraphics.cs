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
        foreach (var color in new[] { "color", "projection_color", "cut_color", "surface_fill_color", "cut_fill_color" })
            graphics.Add(color, Str(7));
        graphics.Add("projection_weight", Int(1, 16));
        graphics.Add("cut_weight", Int(1, 16));
        graphics.Add("transparency", Int(0, 100));
        graphics.Add("halftone", Flag);
        graphics.Add("reset", Flag);
        return graphics;
    }

    private static IEnumerable<BimOperation> Graphics()
    {
        const string topic = "bim_graphics";
        yield return Op(topic, "get_element_graphics",
            "Inspect per-element line, fill, halftone and transparency overrides and category settings in a view. Use IDs, a handle or selection. Defaults to the active view.",
            ViewFields(Targets(true)), check: CheckTargets);
        var graphics = GraphicChanges(Targets());
        yield return Op(topic, "override_element_graphics",
            "Change only supplied overrides in one view. color sets both line colors. Use #RRGGBB or default for lines. Fill colors set solid foregrounds. reset=true alone clears all overrides. Use IDs, a handle or selection.",
            graphics, action: BimAction.Preview, check: CheckTargets);
        var visibility = ViewFields(Targets());
        visibility.Add("hidden", Flag);
        yield return Op(topic, "set_element_visibility",
            "Hide or unhide just these elements in one view. This changes individual overrides. Category and filter controls still apply.",
            visibility, ["hidden"], BimAction.Preview, CheckTargets);
        var read = ViewFields(Page());
        read.Add("category_names", Many(Str(), 100));
        read.Add("name_contains", Str());
        yield return Op(topic, "get_category_graphics",
            "Read view category visibility, object style colors and view overrides. Use category_names with OST_ keys or exact local names.",
            read);
        var category = GraphicChanges();
        category.Add("hidden", Flag);
        category.Add("category_names", Many(Str(), 100));
        yield return Op(topic, "set_category_graphics",
            "Set category visibility or graphic overrides in this view. Color affects outlines. Other fields match override_element_graphics.",
            category, ["category_names"], BimAction.Preview);
        yield return Op(topic, "list_view_filters", "Read ordered filter IDs, visibility, enabled state and graphic overrides in a view.", ViewFields());
        var create = ViewFields(Targets());
        create.Add("filter_name", Str());
        create.Add("apply_to_view", Flag);
        yield return Op(topic, "create_selection_filter", "Save an element set as a named Revit selection filter. Set apply_to_view=true to attach it to one view.",
            create, ["filter_name"], BimAction.Preview, CheckTargets);
        var filter = GraphicChanges();
        filter.Add("filter_id", Id);
        filter.Add("visible", Flag);
        filter.Add("enabled", Flag);
        filter.Add("remove", Flag);
        yield return Op(topic, "set_view_filter",
            "Attach an existing selection or parameter filter, edit just this view's filter overrides or use remove=true alone to detach it. Does not delete the filter or change its rules.",
            filter, ["filter_id"], BimAction.Preview);
        var isolate = ViewFields(Targets());
        isolate.Add("clear_existing", Flag);
        yield return Op(topic, "isolate_elements_in_view",
            "Temporarily isolate targets in one view. To replace existing temporary visibility, explicitly set clear_existing=true.",
            isolate, action: BimAction.Preview, check: CheckTargets);
        yield return Op(topic, "clear_temporary_isolate",
            "Restore visibility by disabling Temporary Hide/Isolate only.", ViewFields(), action: BimAction.Preview);
        var select = Targets();
        select.Add("focus", Flag);
        yield return Op("bim_elements", "select_elements_by_id",
            "Change the live selection immediately. Accepts element_ids, result_handle or use_active_selection. focus=true zooms within the current drawing.",
            select, action: BimAction.Ui, check: CheckTargets);
    }
}
