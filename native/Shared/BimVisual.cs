using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static IEnumerable<BimOperation> VisualTools()
    {
        const string topic = "bim_views";
        var map = ViewFields(Page(0));
        map.Add("category_names", Many(Str(), 50));
        map.Add("element_ids", Many(Id, 500));
        map.Add("region_norm", Many(Num(0, 1), 4, 4));
        map.Add("point_norm", Many(Num(0, 1), 2, 2));
        map.Add("pixel_size", Int(256, 2048));
        map.Add("frame_id", Str(32, 32));
        map.Add("viewport_id", Id);
        map.Add("link_instance_id", Id);
        map.Add("linked_element_ids", Many(Id, 500));
        map.Add("tolerance_px", Int(0, 12));
        map.Add("include_annotations", WithHelp(Flag,
            "Include annotations in broad picks. An explicit annotation category or ID includes annotations by default. Set false to exclude them."));
        map.Add("store", Flag);
        yield return Op(topic, "map_view_elements",
            "Find elements in a Revit image. Pass frame_id from capture_revit_view with point_norm [x,y] or region_norm [left,top,right,bottom], 0 to 1 from the top left. Sheets return placements. Use OST_Viewports for viewports only. Repeat with viewport_id set to the placement ID to look inside a plan, section, elevation or drafting view. A 3D point finds the nearest face, including glass. Check part_id for a nested component. 2D picks rank candidates. Check alternatives before editing. drawing_point_ft is on the drawing plane for detail lines and notes, not a model face. Use tolerance_px for near misses (outside_box_px). For annotations, specify their category or IDs, or set include_annotations=true. Use link_instance_id for one link in a plan or section. store=true saves ALL host matches. Without a frame, list full view bounds only.",
            map, check: CheckVisualRegion);

        var inspect = ViewFields(Targets(true));
        inspect.Add("include_checks", Flag);
        inspect.Add("issues_only", Flag);
        inspect.Add("check_occlusion", Flag);
        inspect.Add("check_drawing", Flag);
        inspect.Add("max_occluders", Int(1, 20));
        yield return Op(topic, "inspect_view_visibility",
            "Check visibility in a view. status_counts covers all targets. Visible elements may be obscured. check_occlusion=true estimates 3D ray blockage or 2D host box overlap (partial_overlap or full_overlap). Unverified means no estimate. Read occlusion_note. For many targets use issues_only=true and limit=500. For one model element in a plan, section or elevation, check_drawing=true tests changed pixels on a temporary detail without annotations. Omit issues_only. Check drawing_test and confirm on the original drawing.",
            inspect, check: CheckTargets);
    }

    private static void CheckVisualRegion(JsonElement args)
    {
        bool hasRegion = args.TryGetProperty("region_norm", out var region);
        bool hasPoint = args.TryGetProperty("point_norm", out _);
        if (hasRegion && hasPoint)
            throw new ArgumentException("Use either region_norm or point_norm, not both.");
        if (args.TryGetProperty("viewport_id", out _) && !args.TryGetProperty("frame_id", out _))
            throw new ArgumentException("viewport_id needs a sheet frame_id from capture_revit_view.");
        if ((hasRegion || hasPoint) && !args.TryGetProperty("frame_id", out _))
            throw new ArgumentException("Point and region picks need frame_id from capture_revit_view on this connection. Omit the point or region to list full view bounds.");
        if (args.TryGetProperty("tolerance_px", out _) && !hasPoint)
            throw new ArgumentException("Use tolerance_px only with a 2D point.");
        if (args.TryGetProperty("link_instance_id", out _))
        {
            if (!args.TryGetProperty("frame_id", out _) || args.TryGetProperty("element_ids", out _) ||
                (args.TryGetProperty("store", out var store) && store.GetBoolean()))
                throw new ArgumentException("For a link, use frame_id and optional linked_element_ids. Linked matches cannot enter a host set.");
        }
        else if (args.TryGetProperty("linked_element_ids", out _))
            throw new ArgumentException("Use linked_element_ids with link_instance_id.");
        if (hasRegion)
        {
            var values = region.EnumerateArray().Select(item => item.GetDouble()).ToArray();
            if (values.Length != 4 || !(values[0] < values[2]) || !(values[1] < values[3]))
                throw new ArgumentException("region_norm must be [left, top, right, bottom] with left < right and top < bottom.");
        }
    }
}
