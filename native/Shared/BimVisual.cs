using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static IEnumerable<BimOperation> VisualTools()
    {
        const string topic = "bim_views";
        var map = ViewFields(Page());
        map.Add("category_names", Many(Str(), 50));
        map.Add("element_ids", Many(Id, 500));
        map.Add("region_norm", Many(Num(0, 1), 4, 4));
        map.Add("point_norm", Many(Num(0, 1), 2, 2));
        map.Add("pixel_size", Int(256, 2048));
        map.Add("include_annotations", Flag);
        map.Add("store", Flag);
        yield return Op(topic, "map_view_elements",
            "Maps visible elements in a graphical view or sheet to normalized [0..1] and pixel bounding boxes matching capture_revit_view (top-left origin). Supports region/point hit-testing (region_norm: [left, top, right, bottom] or point_norm: [x, y]) to find exact Revit element IDs in a screenshot area, ordered front-to-back.",
            map, check: CheckVisualRegion);

        var inspect = ViewFields(Targets(true));
        inspect.Add("check_occlusion", Flag);
        inspect.Add("max_occluders", Int(1, 20));
        yield return Op(topic, "inspect_view_visibility",
            "Explains whether target elements are visible, hidden, clipped, or occluded in a view - checking collector membership, per-element hide, temporary hide/isolate, category/subcategory visibility, view filters, plan view range, crop/section box, phase/phase filter, workset, design option, and optional ray/depth occlusion (check_occlusion=true).",
            inspect, check: CheckTargets);
    }

    private static void CheckVisualRegion(JsonElement args)
    {
        bool hasRegion = args.TryGetProperty("region_norm", out var region);
        bool hasPoint = args.TryGetProperty("point_norm", out _);
        if (hasRegion && hasPoint)
            throw new ArgumentException("Use either region_norm or point_norm, not both.");
        if (hasRegion)
        {
            var values = region.EnumerateArray().Select(item => item.GetDouble()).ToArray();
            if (values.Length != 4 || !(values[0] < values[2]) || !(values[1] < values[3]))
                throw new ArgumentException("region_norm must be [left, top, right, bottom] with left < right and top < bottom.");
        }
    }
}
