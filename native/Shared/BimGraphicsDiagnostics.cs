using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static IEnumerable<BimOperation> GraphicsDiagnostics()
    {
        const string topic = "bim_graphics";
        var diagnose = ViewFields(Targets(true));
        diagnose.Add("include_geometry_subcategories", Flag);
        diagnose.Add("include_materials", Flag);
        yield return Op(topic, "diagnose_element_graphics",
            "Traces Revit's complete graphics precedence stack for target elements in a view: view template locks, per-element overrides, ordered view filters, phase graphic overrides, category overrides, geometry subcategory object styles & overrides, and material shading/patterns. Identifies the exact winning source for projection/cut line colors, line patterns, weights, fills, halftone, and transparency, plus the minimal RevitMCP operation to change it.",
            diagnose, check: CheckTargets);
        var patterns = Page();
        patterns.Add("kind", One("line", "fill", "all"));
        patterns.Add("name_contains", Str());
        yield return Op(topic, "list_graphic_patterns",
            "Lists project line patterns and fill patterns (model or drafting, solid vs hatched) with exact IDs and names for graphics overrides and diagnostics.",
            patterns);
        var subcategory = GraphicChanges();
        subcategory.Add("category_name", Str());
        subcategory.Add("subcategory_names", Many(Str(), 50));
        subcategory.Add("subcategory_ids", Many(Id, 50));
        subcategory.Add("hidden", Flag);
        subcategory.Add("projection_pattern_id", Id);
        subcategory.Add("cut_pattern_id", Id);
        yield return Op(topic, "set_subcategory_graphics",
            "Overrides view graphics (line color, weight, line pattern, fill, halftone, transparency, or reset) or visibility for one or more subcategories (e.g., `Doors` -> `Frame/Mullion`, `Elevation Swing`, `Glass`) in a view. Specify `category_name` + `subcategory_names` or `subcategory_ids`.",
            subcategory, action: BimAction.Preview, check: args =>
            {
                bool hasCategory = args.TryGetProperty("category_name", out _);
                bool hasNames = args.TryGetProperty("subcategory_names", out _);
                bool hasIds = args.TryGetProperty("subcategory_ids", out _);
                if (hasIds)
                {
                    if (hasCategory || hasNames)
                        throw new ArgumentException("Supply either category_name + subcategory_names or subcategory_ids, not both.");
                }
                else if (!hasCategory || !hasNames)
                {
                    throw new ArgumentException("Supply category_name + subcategory_names, or subcategory_ids.");
                }
            });
    }
}
