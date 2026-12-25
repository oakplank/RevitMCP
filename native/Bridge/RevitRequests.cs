namespace RevitMCP;

// Phrases describe tasks whose everyday names differ from Revit's operation
// names. Match whole phrases as sets of words, so punctuation, order and
// intervening element names or numbers don't matter. Never use these to run a tool.
internal static class RevitRequests
{
    // One line for operations whose names hide a useful capability or limit.
    // Keep this separate from the keyword index. A client can reason from the
    // whole catalog once without loading 160 schemas or repeating a search.
    internal static readonly IReadOnlyDictionary<string, string> Scope = new Dictionary<string, string>
    {
        ["get_revit_project_info"] = "Project number, file and active view. For Project Information fields use project_info_element_id with get_element_properties",
        ["get_project_context"] = "Phases, worksets, design options and link placements",
        ["audit_model_health"] = "Warnings, repeated room numbers and marks, room issues, CAD and unused types",
        ["filter_elements"] = "Find instances by category, view, level, phase, parameter or tag status. Read chosen fields with table",
        ["summarize_elements"] = "Group by fields and total measurements, including by system or size",
        ["get_element_properties"] = "Stored fields on an object or its type, workset, host, room boundaries",
        ["get_element_relationships"] = "Hosts, inserts, dependents, adjacent rooms",
        ["inspect_mep_connections"] = "Physical ports and joints in one model. Excludes circuit logic",
        ["get_view_annotations"] = "Tags, text, dimensions and detail lines",
        ["inspect_view_visibility"] = "Hidden, clipped or overlapping. Can test drawn lines",
        ["diagnose_element_graphics"] = "Why a line, color or pattern looks wrong",
        ["list_views"] = "Find placed or unplaced drawings and their sheets",
        ["update_element_parameters"] = "Write instance or type fields, including marks and numbers. Type edits affect all instances",
        ["place_family_instances"] = "Place loaded point families, including doors and windows",
        ["update_view"] = "Name, scale, template, crop or plan view range",
        ["update_sheet"] = "Name or number only",
        ["list_revisions"] = "Project revisions or one sheet's revision schedule and numbers",
        ["update_annotation"] = "Move or change tags and text notes",
        ["set_category_graphics"] = "Hide or restyle a category in one view",
        ["update_schedule"] = "Fields, sorting, filtering, grouping and appearance",
        ["get_revit_schema_context"] = "Search this model for category, family, type, level and parameter names",
        ["resolve_revit_targets"] = "Resolve exact names to IDs and keys. Check ambiguous matches",
        ["list_family_types"] = "Loaded families and system types, including unplaced types",
        ["list_element_parameters"] = "Find a field on one object, its key, storage and values",
        ["get_linked_elements"] = "Read instances in one link. Host and link IDs are separate",
        ["get_element_materials"] = "Layers, finishes, paint, area and volume",
        ["get_element_locations"] = "Positions, rotation, endpoints and model bounds in feet",
        ["find_intersections"] = "Interference in the host or with one linked model",
        ["measure_distance"] = "Point distance, parallel wall gap or solid faces along a line",
        ["capture_revit_view"] = "See a drawing or close-up without switching views",
        ["activate_view"] = "Open an existing view or sheet on screen",
        ["get_view_settings"] = "Read scale, template, crop and plan view range",
        ["list_sheets"] = "Placed views, sheet numbers, collections, titles and scales",
        ["get_sheet_layout"] = "Viewport positions, title blocks and overlaps",
        ["create_parameter_filter"] = "New rule for elements that match a value. Use set_view_filter to style it",
        ["set_view_filter"] = "Apply, style, hide or remove a view filter",
        ["set_element_visibility"] = "Hide or unhide individual objects in a view",
        ["override_element_graphics"] = "Set line and fill styles on chosen objects in one view",
        ["plan_and_execute_workflow"] = "Run related edits in order and keep them as one Undo step",
        ["get_execution_journal"] = "Find commit receipts after a lost reply and find stored snapshots"
    };

    internal const string Limits =
        "Built-in operations do not open or save projects, reload links, synchronize projects, send mail, publish to cloud services, purge, run engineering or building code checks, " +
        "route MEP systems or create standalone stairs, railings or rebar. Use Revit for Undo. A matching noun alone does not establish support.";

    internal static readonly IReadOnlyDictionary<string, string> Phrases = new Dictionary<string, string>
    {
        ["get_revit_project_info"] = "active project|current document|active view name|current file",
        ["get_active_selection"] = "count selected objects|how many did I select|count the selection|picked objects",
        ["filter_elements"] = "missing parameter|empty mark|missing fire rating|missing tags|need tags|two tags|untagged elements|multiple tags",
        ["get_element_properties"] = "element owner|checked out|element data|inspect properties",
        ["get_element_relationships"] = "adjacent rooms|door rooms|hosted inserts|parent elements|dependent elements",
        ["get_related_element_properties"] = "host parameters|host properties|host fire rating|fire rating of door hosts",
        ["get_element_materials"] = "wall type layers|layer build up|floor layers|roof layers|wall buildup|wall assembly|compound structure",
        ["inspect_revit_links"] = "loaded linked models|linked models unloaded|loaded links|unloaded links|unloaded models|link transform",
        ["get_linked_elements"] = "linked elements|linked equipment|linked fixtures|linked doors|linked walls",
        ["inspect_mep_connections"] = "duct connections|pipe connections|open ends|open connectors|unconnected equipment|disconnected ducts|disconnected pipes|conduit ends",
        ["measure_distance"] = "clear distance|measure gap|wall clearance|face to face distance",
        ["summarize_elements"] = "quantity takeoff|total area|total length|count by type|count by category|types in use",
        ["update_element_parameters"] = "edit room number|set room number|renumber rooms|renumber doors|renumber elements|set marks|set element comments|edit comments|set fire rating",
        ["rename_element_type"] = "rename type|edit type name",
        ["change_element_type"] = "swap types|swap doors|replace family type",
        ["set_element_pinned"] = "pin elements|pin grids|pin levels|pin selection|unpin selection|pin links|unpin elements",
        ["set_element_phase"] = "demolish elements|phase created|phase demolished|demolition phase",
        ["place_family_instances"] = "place doors|place windows|place furniture|place casework|place fixtures|place equipment",
        ["create_dimension"] = "dimension string|dimension chain|dimension grids|dimension walls|dimension references",
        ["list_views"] = "unplaced views|views not on sheets|which sheet holds a view|list floor plans|building elevation|building sections",
        ["get_view_settings"] = "view scale|plan scale|view template applied|template applied to a plan|crop settings|view phase",
        ["update_view"] = "set scale|edit scale|set crop|rename view|apply template|set detail level|set display style|set section box",
        ["create_view"] = "cut section|create section|create detail view|create floor plan|create callout",
        ["duplicate_view"] = "duplicate plan|duplicate detailing|duplicate dependent",
        ["capture_revit_view"] = "view image|screen shot|capture plan|close up|see drawing",
        ["map_view_elements"] = "pick point|image coordinates|identify object|select by pixel|pixel coordinates",
        ["set_category_graphics"] = "hide category|category off|furniture off|hide furniture|hide casework|turn off grids",
        ["override_element_graphics"] = "override line weight|override cut pattern|element transparency",
        ["isolate_elements_in_view"] = "isolate selection|isolate category",
        ["inspect_view_visibility"] = "not visible|missing from view|hidden elements|view visibility",
        ["get_view_annotations"] = "list notes|read notes|list dimensions|find room tag|annotation by id|tag leaders",
        ["list_annotation_types"] = "tag families|tag symbols|text styles|dimension types",
        ["check_annotation_layout"] = "overlapping tags|tag clashes|annotation overlap|tag clearance|overlap labels|labels on top of one another",
        ["update_annotation"] = "move label|move tag|edit leader|adjust leader|edit text note|arrange tags",
        ["edit_tag_family"] = "tag font|tag text size|label width",
        ["tag_all_in_view"] = "tag entire view|tag every|tag all untagged|plan needs labels",
        ["create_schedule"] = "build schedule|create schedule|generate schedule",
        ["update_schedule"] = "group schedule|sort schedule|schedule grand total|rename schedule|schedule formatting",
        ["get_schedule_rows"] = "read schedule|schedule body|schedule values|schedule data",
        ["get_sheet_layout"] = "review viewport positions|review drawing positions|sheet layout|overlap viewports|sheet contents",
        ["update_sheet"] = "rename sheet|renumber sheet|set sheet name|set sheet number|edit sheet number|edit sheet name",
        ["place_view_on_sheet"] = "place plan on sheet|place view on sheet|place schedule on sheet|drop plan on sheet|drop view on sheet",
        ["move_viewport"] = "move drawing|move viewport|reposition plan|view title line|viewport title line",
        ["align_viewports"] = "align drawings|align plans|same spot on sheets|same position on sheets",
        ["remove_view_from_sheet"] = "unplace view|unplace schedule|remove viewport|remove view from sheet",
        ["paint_faces"] = "paint wall|paint floor|paint surface|finish on a wall face",
        ["update_material"] = "material rgb|set material color|edit material color|material shading",
        ["snapshot_model_state"] = "take snapshot|record baseline|save snapshot",
        ["diff_model_state"] = "since snapshot|compare snapshot|differences from snapshot|differ from snapshot|compare baseline|diff baseline",
        ["get_execution_journal"] = "earlier edit|previous edit|last commit|edit history|commit receipt|lost reply",
        ["prepare_workflow"] = "reuse workflow|repeat edit|workflow template|save workflow"
    };
}
