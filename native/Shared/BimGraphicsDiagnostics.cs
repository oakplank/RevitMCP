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
        diagnose.Add("include_trace", Flag);
        yield return Op(topic, "diagnose_element_graphics",
            "Diagnoses element graphics in a view. Groups projection and cut line colors, patterns, weights, fills, halftone and transparency by effective source on demand. Use include_trace=true for all overrides, view filters, phases, subcategory object styles and materials.",
            diagnose, check: CheckTargets);
        var patterns = Page();
        patterns.Add("kind", One("line", "fill", "all"));
        patterns.Add("name_contains", Str());
        yield return Op(topic, "list_graphic_patterns",
            "List line and fill pattern IDs. Only Drafting fills can be used in view overrides.",
            patterns);
        var subcategory = GraphicChanges();
        subcategory.Add("category_name", Str());
        subcategory.Add("subcategory_names", Many(Str(), 50));
        subcategory.Add("subcategory_ids", Many(new { type = new[] { "integer", "string" }, minimum = int.MinValue, minLength = 1, maxLength = 19 }, 50));
        subcategory.Add("hidden", Flag);
        yield return Op(topic, "set_subcategory_graphics",
            "Overrides view graphics (line color, weight, line pattern, fill, halftone, transparency, or reset) or visibility for one or more subcategories (e.g., `Doors` -> `Frame/Mullion`, `Elevation Swing`, `Glass`) in a view. Specify `category_name` + `subcategory_names` or `subcategory_ids` from get_category_graphics. Built-in subcategory IDs are negative.",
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
