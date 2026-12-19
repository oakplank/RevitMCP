namespace RevitMCP;

internal static partial class BimCatalog
{
    private static IEnumerable<BimOperation> GeometryTools()
    {
        const string topic = "bim_geometry";
        var location = Targets(true);
        location.Add("view_id", Id);
        location.Add("include_bounding_box", Flag);
        location.Add("include_adaptive_points", Flag);
        location.Add("length_unit", One("ft", "mm", "m", "in"));
        yield return Op(topic, "get_element_locations",
            "Read point, curve, model bounds, rotation, family axes, flipped state and adaptive points. Default units are feet. Use view_id for view-specific bounds. Rotation is null where unsupported.",
            location, check: CheckTargets);
        var related = Targets(true);
        related.Add("max_depth", Int(1, 12));
        related.Add("max_children", Int(1, 200));
        related.Add("include_dependents", Flag);
        yield return Op(topic, "get_element_relationships",
            "Read host and parent chains, wall inserts, subcomponents, owner views and adjacent rooms. include_dependents=true also scans for face-hosted families and returns separate dependent IDs. Children default to the first 50.",
            related, check: CheckTargets);
        yield return Op(topic, "check_wall_openings",
            "Probe nine paths through the middle of each door or window. Checks wall solids and insert membership on straight, vertical basic walls. Does not assess clear width or frame geometry.",
            Targets(true), check: CheckTargets);
        yield return Op(topic, "repair_wall_opening",
            "Recompute a fully blocked door or window in place. Supply a different compatible temporary type in the same family. Restores the original type. Checks cuts, identity, pose and writable instance values.",
            new() { ["element_id"] = Id, ["temporary_type_id"] = Id }, ["element_id", "temporary_type_id"], BimAction.Preview);
        var parameters = Targets(true);
        parameters.Add("max_depth", Int(1, 12));
        parameters.Add("source_parameter_names", Many(Str(), 30));
        parameters.Add("related_parameter_names", Many(Str(), 30));
        yield return Op(topic, "get_related_element_properties",
            "Read the named parameters on each instance and its hosts, parent families and level. Exact local names or built-in keys.",
            parameters, ["related_parameter_names"], check: CheckTargets);
        yield return Op(topic, "get_element_materials",
            "Inspect material colors, painted faces, computed quantities and compound type layers for wall, floor or roof instances.",
            Targets(true), check: CheckTargets);
        var hits = Targets(true);
        hits.Add("category_names", Many(Str(), 30));
        hits.Add("view_id", Id);
        hits.Add("max_hits", Int(1, 200));
        yield return Op(topic, "find_intersections",
            "Check up to 50 source elements against category instances using Revit interference rules. Joined geometry and unsupported categories can be excluded by Revit. No clearance inference.",
            hits, ["category_names"], check: CheckTargets);
        var refs = new Dictionary<string, object> { ["element_id"] = Id, ["limit"] = Int(1, 500) };
        yield return Op(topic, "get_geometry_references",
            "Find dimension references on native planar faces, straight edges and family reference planes. Includes stable keys, axes and sample points in model feet.",
            refs, ["element_id"]);
    }
}
