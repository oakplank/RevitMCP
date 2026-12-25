namespace RevitMCP;

// The same short descriptions help search and explain which operation to use.
// A guide contains only operations available on this connection.
internal static class BimGuides
{
    internal record Step(string Operation, string Use);
    internal record Guide(string Name, string Advice, params Step[] Steps);

    private static readonly Guide[] Guides =
    [
        new("elements", "Count before expanding rows. Check level, phase, design options and zero dimensions. Use blank_or_missing to find unset values. A result_handle refers to the whole set, even when you request zero rows.",
            new("get_active_selection", "Read the objects I selected or picked."),
            new("get_active_view_elements", "List visible instances in one view."),
            new("summarize_elements", "Count by type, level or parameter. Sum quantities with measures. For framing distinguish cut length (STRUCTURAL_FRAME_CUT_LENGTH) from system length (INSTANCE_LENGTH_PARAM). Use parameter_names for joint groups or link_instance_id for one link. Check missing values."),
            new("filter_elements", "Find instances by category and criteria. Use level_ids for several levels, level_parameter for reference levels and table for compact rows. Reuse a group's where_all with limit=0."),
            new("list_stored_elements", "Recover a saved selection by label and check its membership."),
            new("list_family_types", "Find available types of doors, windows and other loaded families."),
            new("get_element_properties", "Read specific values from the set with parameter_names.")),
        new("parameters", "Use stable built-in keys or GUIDs. Check instance versus type ownership. A type edit can affect objects outside the selection.",
            new("list_project_parameters", "Check shared parameter bindings and categories."),
            new("list_element_parameters", "Check keys, units, storage and editability. Built-in names like DOOR_WIDTH and GENERIC_WIDTH can refer to the same ID."),
            new("snapshot_model_state", "Set parameter_names to record the original values. Use expect for exact targets and values, then include verify_snapshot_id in the preview."),
            new("update_element_parameters", "Change parameter values such as fire rating, mark or comments. Pass expected_value to reject stale data."),
            new("sync_element_parameter_values", "Copy values between parameters on each element."),
            new("diff_model_state", "Verify committed changes with allowed_changed_handle. Check unexpected_changed_ids and warnings.")),
        new("views", "Use IDs for repeated names. Check the view template and scope box before adjusting crop or visibility.",
            new("list_views", "Find placed or unplaced views by placement, including sheet and viewport IDs."),
            new("get_view_settings", "Inspect scale, crop and orientation. For plans, check view_range, its direction, level offsets and template control."),
            new("create_view", "Create a plan, section, elevation, detail, callout or 3D view."),
            new("update_view", "Rename a view or change its scale, display style, template, section box or plan cut height (view_range.cut.offset_mm)."),
            new("fit_view_crop", "Fit the crop around specific elements. Check in_view_count and outside_view_count. Confirm the highlighted targets in a capture of the drawing."),
            new("capture_revit_view", "Use visible for the current zoom or active with view_id and optional focus_ids for a close-up."),
            new("map_view_elements", "Use frame_id and point_norm [x,y] from the top left. Check the 3D face or ranked 2D candidates. On a sheet, repeat with viewport_id for the placed view. Use drawing_point_ft for notes, link_instance_id for a link and include_annotations=true for labels.")),
        new("graphics", "Check one element in one view first. Distinguish selection highlighting from printed graphics. Check a neighbor after an override.",
            new("inspect_view_visibility", "Find why an object is hidden, clipped or missing in a view. Use check_occlusion=true for a box or ray estimate. Full overlap can still show lines. For a single model element, check_drawing=true tests a temporary detail. Inspect the original image."),
            new("diagnose_element_graphics", "Trace why an object appears colored or dashed and which setting controls edges, line weight, transparency or fill."),
            new("list_view_filters", "Inspect the order and visibility. Pass filter_id alone for rules and project count."),
            new("list_filter_parameters", "Find common filter keys by category."),
            new("create_parameter_filter", "Check expected_count across the project. Revit can treat empty text as set and include blank text in negative rules."),
            new("set_view_filter", "Attach and style a filter on one view. Use $1 after creating a filter in the same workflow."),
            new("set_element_visibility", "Hide or unhide specific elements in the view."),
            new("override_element_graphics", "Set surface_fill_id=keep when recoloring an existing hatch. Use surface_background_color for its background. Use replace_previous=true to replace an earlier step. reset=true clears all overrides."),
            new("capture_revit_view", "Confirm edges and fills at the same crop. For an unsaved edit use capture=compare on its preview.")),
        new("annotations", "Resolve the host and the owning view. Keep existing IDs. A suggested point is an estimate. Inspect a detail crop at sheet scale.",
            new("filter_elements", "Use view_id and tag_status=untagged. Add tag_type_id for a specific tag, e.g. a door number. Check tag_scope.not_shown. For a link use get_linked_elements with host_view_id."),
            new("get_view_annotations", "Read tag IDs and targets. Use kind=tag and include_hidden=true for hidden tags."),
            new("check_annotation_layout", "Check overlapping labels and dimensions. Use check_linework=true for 1-8 tags together. Inspect leader paths in the preview and recheck after commit."),
            new("update_annotation", "Move a tag head, adjust a leader, rotate a tag or edit a text note."),
            new("tag_elements_by_id", "Keep other types with tag_type_id and skip_existing=same_type. For 1-8 new tags without leaders try auto_layout=true and capture=detail. Use link_instance_id with linked_element_ids."),
            new("tag_rooms", "Tag rooms in the current view."),
            new("tag_all_in_view", "Tag all untagged instances in a view."),
            new("edit_tag_family", "Resize a tag or label, change font size or scale its border. Prefer save_as_name and apply_to_tag_ids.")),
        new("geometry", "Use model XYZ in feet, even for points in a view. Sheet positions use millimetres. Check hosts and dependent elements before moving or repairing them.",
            new("get_element_locations", "Read coordinates, bounds, axes and facing direction."),
            new("get_element_relationships", "Find hosts, inserts, dependents and adjacent rooms connected by a door."),
            new("inspect_mep_connections", "Start with domain=piping, hvac or cable_tray_conduit to include fittings and equipment. Check each link separately. For open ports use connection_state=open. Read total for ports and matching_elements for distinct owners. Use owner_state instead for one row per element. An open end can be intentional."),
            new("measure_distance", "Measure a wall gap at a height or trace a line through selected solids. Use point_ft from 3D picks. Check both faces and openings."),
            new("find_intersections", "Check clashes such as ducts against framing. Supply host sources. Check the host or one link_instance_id at a time. Read scope, complete and coverage_note. For large sets use result_handle and format=pairs. Use limit=500 for simple runs. Start smaller for complex families. Check source_issues. Pass the first scan_id and follow next_offset until null. Verify page_complete on each page. Keep linked_element_id with its link_instance_id."),
            new("check_wall_openings", "Test door or window cuts. Report unknown and unconfirmed openings separately."),
            new("orient_family_instances", "Flip a door hand or change the facing of a window or fixture such as a toilet. If a flip is unavailable, check whether rotation gives the intended orientation."),
            new("get_geometry_references", "Get stable references for dimensions and face paint."),
            new("create_dimension", "Dimension references and verify expected_length_ft.")),
        new("schedules", "Distinguish displayed schedule rows from actual instances. Inspect hidden fields and itemization. Validate totals after changing filters.",
            new("list_schedules", "Find an existing schedule and its placements."),
            new("get_schedule_info", "Read columns, sorting, filters and hidden fields."),
            new("list_schedule_available_fields", "Discover valid field names for the schedule."),
            new("create_schedule", "Create a native schedule from a category and fields."),
            new("update_schedule", "Change schedule columns, headings, filters, grouping and grand totals. sort_fields replaces the group order."),
            new("get_schedule_rows", "Read schedule rows, columns and displayed numbers in bounded pages."),
            new("split_schedule", "Remove placements before splitting or merging. Place each segment with place_view_on_sheet and segment_index starting at 0."),
            new("compare_schedules", "Reconcile schedule totals and rows against releases.")),
        new("sheets", "Check collection and sheet ID even when the number looks unique. Distinguish a view ID from the ID of its placement.",
            new("list_title_blocks", "Use the project title block for create_sheet or add it to an unframed sheet with update_sheet. Prefer the built-in fields, viewport titles and schedules. Keep sheet notes to required drawing information."),
            new("list_views", "Find the sheet that holds a view with placement=placed."),
            new("list_sheets", "Find sheets by number, name or collection. Ask for include_contents to get views with titles and scales."),
            new("list_revisions", "Use sheet_id to see revisions and check for a title block revision schedule. Check printed rows in the PDF. Cloud revisions can remain after clearing explicit revisions."),
            new("get_sheet_layout", "Measure overlaps and margins for titles, viewports and schedule segments. Leave pinned items and saved_position_id assignments fixed unless a move is intended."),
            new("place_view_on_sheet", "Place a view or schedule. A copy can inherit a Saved Position. Only to release it, pass the exact saved_position_id from get_view_settings as detach_saved_position_id."),
            new("move_viewport", "Move a placement or set a viewport title line length in place by placement_id."),
            new("align_viewports", "Line up several viewports along an edge or center."),
            new("capture_revit_view", "Review the full sheet and then focus on a placement."),
            new("export_views_pdf", "Export approved sheets as PDF. This writes files immediately."),
            new("export_views_dwg", "Export approved sheets as DWG. This writes files immediately.")),
        new("materials", "Check the controlling face, type layer or view setting first. Verify a second instance if you change a shared definition.",
            new("get_element_materials", "Inspect layers, quantities and painted faces."),
            new("list_materials", "Find a material by name and check shading."),
            new("paint_faces", "Apply paint or recolor selected surfaces."),
            new("set_layer_materials", "Assign a finish to a layer of a wall, floor, ceiling or roof type."),
            new("update_material", "Change a material throughout the project.")),
        new("families", "Check the category and placement kind before choosing a host. A change to the type can affect many instances.",
            new("inspect_family", "Inspect family symbols, parameters and hosting requirements."),
            new("list_compatible_types", "Find replacement types valid for the complete selection."),
            new("resolve_family_placement", "Determine placement constraints."),
            new("change_element_type", "Swap a type in place."),
            new("get_element_relationships", "Check the intended host and inserts.")),
        new("model", "Start with the target level, phase, type and host. Match units to each field. Check elevations, and use a section to confirm that openings are cut.",
            new("list_levels", "Find level elevations."),
            new("get_view_settings", "Check the target view phase. A new element can default to a later phase."),
            new("list_family_types", "Check loaded families and type IDs."),
            new("resolve_family_placement", "Determine the host, reference level and placement constraints."),
            new("place_family_instances", "Place loaded instances with the intended orientation."),
            new("set_element_phase", "If needed, set the intended creation phase on the new host and instance before tagging."),
            new("get_element_locations", "Verify instance coordinates and facing after placement.")),
        new("project", "Identify the active document first. Treat linked IDs as local to each link. Resolve duplicate names before use.",
            new("get_revit_project_info", "Confirm the active project number, file, view and length units."),
            new("get_project_coordinates", "Find the shared origin, base point and true north."),
            new("get_project_context", "Check phases, worksets, links and design options."),
            new("get_revit_diagnostics", "Inspect queue delays and timing with activity_only=true, even when Revit is busy."),
            new("get_result_page", "Read fields of a large reply on this connection. Follow next_offset to read further rows."),
            new("resolve_revit_targets", "Resolve names and ambiguous references against this document."),
            new("audit_model_health", "Check warnings and project health.")),
        new("plans", "Keep unsupported geometry and unresolved dimensions explicit. Verify each mark against the source and use native measurements to check scale.",
            new("check_house_plan", "Validate a dimensioned plan and its geometry."),
            new("match_house_types", "Match plan marks to project types."),
            new("build_house", "Preview the checked plan and inspect the review captures.")),
        new("workflows", "Use the preview's temporary IDs only during review. After committing, use IDs from the receipt and recheck the live objects.",
            new("snapshot_model_state", "Set parameter_names, include_locations or include_materials for the changes to check. Set label and share_in_journal=true for recovery after reconnecting."),
            new("plan_and_execute_workflow", "Combine edits in a single undo step with references to earlier step outputs."),
            new("get_workflow_result", "Read detailed measurements for one step."),
            new("prepare_workflow", "Reuse a committed edit as a parameterized workflow. Review constants before saving a library."),
            new("get_execution_journal", "Find recent commits and shared snapshots after a disconnect. Check kind=history after restarting Revit if local history was enabled."),
            new("diff_model_state", "Compare recorded fields. Pass allowed_changed_handle or allowed_changed_ids to get unexpected_change_count. Check not_compared.")),
        new("code", "Use a C# method body with doc, view, uidoc, uiapp and cancellation. RevitMCP owns transactions. Check cancellation in loops. No files, network, background work or document switching.",
            new("lookup_revit_api", "Verify overloads in this Revit version."),
            new("execute_revit_code", "Compile with mode=check, then preview. Return small counts, ID samples and exceptions. Verify a capture. Commit using only mode and preview_token."),
            new("get_execution_journal", "Review previous edits and outcomes before considering another request."))
    ];

    internal static readonly IReadOnlyDictionary<string, Guide> Topics = Guides.ToDictionary(g => g.Name);
    internal const string Commit = "A typed preview rolls back and replaces the previous one. Inspect its capture and measurements. To keep it, use commit_bim_edit with its token before the next preview. Use the IDs from the commit for new objects. Live reads show committed edits.";

    // Use the topic's own guide if it covers the operation, otherwise the last
    // one that does. The code guide applies only to operations found nowhere else.
    internal static string For(string operation, string topic)
    {
        var names = Guides.Where(g => g.Steps.Any(s => s.Operation == operation)).Select(g => g.Name).ToArray();
        return names.Length == 0 || names.Contains(topic) ? topic : names.LastOrDefault(n => n != "code") ?? "code";
    }
    internal static readonly IReadOnlyDictionary<string, string> Purposes =
        Guides.SelectMany(g => g.Steps).GroupBy(s => s.Operation)
            .ToDictionary(g => g.Key, g => string.Join(' ', g.Select(s => s.Use.Split('.', 2)[0])));
}
