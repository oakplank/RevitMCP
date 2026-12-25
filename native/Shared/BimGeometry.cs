namespace RevitMCP;

internal static partial class BimCatalog
{
    private static string[] FamilyPlanes =>
    [
        "Left", "CenterLeftRight", "Right", "Front", "CenterFrontBack", "Back",
        "Bottom", "CenterElevation", "Top", "StrongReference", "WeakReference"
    ];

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
        yield return Op(topic, "measure_distance",
            "Measure point distance, a line through solids or a wall face gap at one height. " +
            "Pass start_ft and end_ft in host model coordinates. Optionally intersect this line with element_ids or a result_handle (up to 256) for solid spans. " +
            "For a wall gap instead, give two ordered parallel basic wall element_ids and elevation_ft (project_elevation_ft plus height). station is the fraction along their common run from the first wall's start (default 0.5). " +
            "For one link use link_instance_id and linked_element_ids. Check measured for a wall gap. For a line require complete and bounded=true for gaps between solids. A single line cannot establish overall clearance. Output length_unit defaults to ft.",
            new()
            {
                ["start_ft"] = Point, ["end_ft"] = Point, ["length_unit"] = One("ft", "mm", "m", "in", "cm"),
                ["element_ids"] = Many(Id, 256), ["result_handle"] = Str(64),
                ["link_instance_id"] = Id, ["linked_element_ids"] = Many(Id, 256),
                ["elevation_ft"] = Num(), ["station"] = Num(0, 1)
            }, check: input =>
            {
                bool line = input.TryGetProperty("start_ft", out _);
                bool walls = input.TryGetProperty("elevation_ft", out _);
                if (line != input.TryGetProperty("end_ft", out _) || line == walls || line && input.TryGetProperty("station", out _))
                    throw new ArgumentException("Choose start_ft and end_ft, or elevation_ft for a pair of walls. station applies to walls only.");
                bool host = input.TryGetProperty("element_ids", out var ids);
                bool linked = input.TryGetProperty("linked_element_ids", out var other);
                bool handle = input.TryGetProperty("result_handle", out _);
                if (linked != input.TryGetProperty("link_instance_id", out _) || linked && (host || handle) || host && handle)
                    throw new ArgumentException("Choose element_ids, result_handle, or linked_element_ids with link_instance_id.");
                if (walls && (handle || !(host || linked) || (host ? ids : other).GetArrayLength() != 2))
                    throw new ArgumentException("A wall gap needs two ordered wall IDs.");
            });
        var connections = Page(0);
        connections.Add("category_names", WithHelp(Many(Str(), 30),
            "Use exact local category names or keys. For rigid pipes, fittings and accessories use OST_PipeCurves, OST_PipeFitting and OST_PipeAccessory. Omit categories to check the whole domain."));
        connections.Add("element_ids", Many(Id, 5000));
        connections.Add("link_instance_id", Id);
        connections.Add("linked_element_ids", Many(Id, 5000));
        connections.Add("result_handle", Str(64));
        connections.Add("domain", One("piping", "hvac", "cable_tray_conduit"));
        connections.Add("connection_state", WithHelp(One("open", "connected", "all"),
            "One row per port. Default open. Read matching_elements for the number of distinct owners. Use all to trace peers. Open and connected sets can overlap."));
        connections.Add("owner_state", WithHelp(One("all", "fully_open", "partly_connected", "fully_connected", "surface_only", "no_connection"),
            "One row per element instead of connection_state. no_connection includes equipment with connection faces but no port. owner_counts cover owners_in_domain before state filtering."));
        connections.Add("phase_id", NonnegativeId);
        connections.Add("phase_statuses", Many(One("new", "existing", "demolished", "temporary", "past", "future"), 6));
        connections.Add("store", Flag);
        FilterFields(connections);
        yield return Op(topic, "inspect_mep_connections",
            "Find disconnected pipe, duct, fitting or equipment ports. Use domain alone to scan curves, families and fabrication parts in the host or one link_instance_id. " +
            "Narrow by category_names, element_ids or result_handle (linked_element_ids in a link). Pair phase_id and phase_statuses for category or domain scans. " +
            "Default open ports. Use connection_state=all to trace peers or owner_state for one row per element. Check outside_domain_elements, without_connectors and unavailable. Only complete host scans store matching owners. " +
            "Host feet, sizes in mm. Electrical circuits excluded. An open end can be intentional. " + SetHelp + FilterHelp,
            connections, check: input =>
            {
                bool linked = input.TryGetProperty("link_instance_id", out _);
                if (linked && (input.TryGetProperty("element_ids", out _) || input.TryGetProperty("result_handle", out _) ||
                    input.TryGetProperty("label", out _) || input.TryGetProperty("verify_on_edit", out _) ||
                    input.TryGetProperty("store", out var store) && store.ValueKind == System.Text.Json.JsonValueKind.True))
                    throw new ArgumentException("Links are read-only. Use category_names or linked_element_ids without host IDs or stored sets.");
                if (!linked && input.TryGetProperty("linked_element_ids", out _))
                    throw new ArgumentException("Supply link_instance_id with linked_element_ids.");
                int sources = new[] { "category_names", "element_ids", "linked_element_ids", "result_handle" }.Count(k => input.TryGetProperty(k, out _));
                if (sources > 1 || sources == 0 && !input.TryGetProperty("domain", out _))
                    throw new ArgumentException(linked ? "Use domain alone, category_names or linked_element_ids." : "Use domain alone, category_names, element_ids or result_handle.");
                if (input.TryGetProperty("owner_state", out _) && input.TryGetProperty("connection_state", out _))
                    throw new ArgumentException("Choose owner_state for elements or connection_state for ports. To count elements with open ports, use only connection_state=open and read matching_elements.");
                if (input.TryGetProperty("phase_id", out _) != input.TryGetProperty("phase_statuses", out _) ||
                    input.TryGetProperty("phase_id", out _) && sources > 0 && !input.TryGetProperty("category_names", out _))
                    throw new ArgumentException("Pair phase_id with phase_statuses on a domain or category scan. For a set, filter its owners first.");
            });

        var related = Targets(true);
        related.Add("max_depth", Int(1, 12));
        related.Add("max_children", Int(1, 200));
        related.Add("include_dependents", Flag);
        yield return Op(topic, "get_element_relationships",
            "Read host and parent chains, wall inserts, subcomponents, owner views and adjacent rooms. include_dependents=true also scans for face-hosted families and returns separate dependent IDs. Children default to the first 50.",
            related, check: CheckTargets);
        yield return Op(topic, "check_wall_openings",
            "Probe nine paths through the middle of each door or window. Checks wall solids and insert membership on straight, vertical basic walls. Does not assess clear width or frame geometry. Check status_counts and not_checked on each page.",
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
        hits.Add("link_instance_id", Id);
        hits.Add("max_hits", Int(1, 200));
        hits.Add("scan_id", Str(24));
        hits.Add("format", One("full", "hits", "pairs"));
        yield return Op(topic, "find_intersections",
            "Check source elements (50 per page by default) against host categories under Revit interference rules. Optionally limit host targets to view_id. Sources are always host IDs. " +
            "Use link_instance_id for overlapping volumes at Fine detail in one link (linked_element_id). No clearance checks. Host checks can skip joins and fine detail. Check separate parts by category. " +
            "Read coverage_note and target_count. Closed target worksets make coverage uncertain. On links, nearby_pairs counts source and target boxes inspected together. source_part_id names the first solid hit on the source. reported_hits and hits_by_category count pairs, not design defects. Check small_first_overlap_count and first_overlap_mm3 on linked hits. For large sets use result_handle with format=pairs for compact ID pairs and source_issues, or format=hits for named hits and inconclusive sources. Limit and offset count sources. Start at 0. Follow next_offset even on empty pages. Pass the first scan_id on later pages to detect model or scope changes. Check page_complete each time.",
            hits, ["category_names"], check: input =>
            {
                CheckTargets(input);
                if (input.TryGetProperty("limit", out var size) && input.TryGetProperty("max_hits", out var cap) &&
                    size.GetInt32() * cap.GetInt32() > 25_000)
                    throw new ArgumentException("Reduce limit or max_hits. Their product cannot exceed 25,000 per page.");
                if (input.TryGetProperty("link_instance_id", out _) && input.TryGetProperty("view_id", out _))
                    throw new ArgumentException("Choose one link_instance_id or a host view_id. Link checks cover the linked model.");
            });
        var refs = Page();
        refs.Add("element_id", Id);
        refs.Add("kind", One([.. FamilyPlanes, "planar_face", "straight_edge", "line"]));
        yield return Op(topic, "get_geometry_references",
            "Find exact dimension or paint references. Filter by kind, e.g. planar_face or CenterLeftRight. Follow next_offset for more. For a unique family plane use create_dimension with family_references directly.",
            refs, ["element_id"]);
    }
}
