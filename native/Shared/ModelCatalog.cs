using System.Text.Json;

namespace RevitMCP;

internal static class ModelCatalog
{
    internal static ToolSpec[] Tools { get; } =
    [
        new("get_revit_project_info", "Check the Revit build, open document, project, length unit and active view. Works with no document open.",
            """{"type":"object","properties":{},"additionalProperties":false}"""),
        new("get_active_view_info", "Read the active view ID, name, view type, scale, template and level.",
            """{"type":"object","properties":{},"additionalProperties":false}"""),
        new("list_views", "List views and placements by name fragment or ViewType such as FloorPlan. For drawings by sheet number use list_sheets with include_contents. Use placement=placed for the sheet and placement IDs of each viewport or schedule instance. Use unplaced for graphical views without viewports. Scale is null for sheets, schedules, renderings and perspectives.",
            """
            {"type":"object","properties":{
              "name_contains":{"type":"string"},
              "view_type":{"type":"string"},
              "placement":{"type":"string","enum":["placed","unplaced"]},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":500}
            },"additionalProperties":false}
            """),
        new("list_sheets", "List sheets and view counts by number, name or collection. Numbers can repeat across collections. Set include_contents for drawings, title settings, scales and schedules. A title can be hidden. Check label_measured and the PDF. Scale 96 means 1:96.",
            """
            {"type":"object","properties":{
              "sheet_number":{"type":"string","minLength":1},"name_contains":{"type":"string","minLength":1},
              "sheet_collection_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "include_contents":{"type":"boolean"},"offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":100}
            },"additionalProperties":false}
            """),
        new("list_levels", "Read level IDs, names and elevations in feet, sorted by height. Use project_elevation_ft for model coordinates.",
            """{"type":"object","properties":{},"additionalProperties":false}"""),
        new("get_active_selection", "Read the current selection. If any picks are linked elements or parts, returns references instead of a host set. For whole host elements only: " + BimCatalog.SetHelp,
            """
            {"type":"object","properties":{
              "store":{"type":"boolean"},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":0,"maximum":500}
            },"additionalProperties":false}
            """),
        BimCatalog.InstanceQuery(false),
        BimCatalog.InstanceQuery(true),
        new("list_model_warnings", "Read Revit document warnings, severity and affected element IDs. Optionally filter by description or one affected ID.",
            """
            {"type":"object","properties":{
              "contains":{"type":"string","minLength":1},"element_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},"limit":{"type":"integer","minimum":1,"maximum":100}
            },"additionalProperties":false}
            """),
        new("get_element_properties", "Read parameter values, type, host, position and room measurements with boundary loops. Use element_ids, result_handle (5 rows by default) or use_active_selection=true. " +
            "Use parameter_names for local names or BuiltInParameter keys with type fallback. For all instance parameters use include_parameters=true. " +
            "On demand, omit both for geometry and identity only. Other modes include values by default. populated_only requests nonblank values. Raw values use Revit internal units. Curves marked partial_geometry omit shape data.",
            """
            {"type":"object","properties":{
              "result_handle":{"type":"string","minLength":1,"maxLength":64},"use_active_selection":{"type":"boolean"},
              "populated_only":{"type":"boolean"},"include_parameters":{"type":"boolean"},
              "element_ids":{"type":"array","minItems":1,"maxItems":5000,"items":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19}},
              "parameter_names":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"string","minLength":1}},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":500}
            },"additionalProperties":false}
            """, args =>
            {
                BimCatalog.CheckTargets(args);
                if (args.TryGetProperty("include_parameters", out var include) && !include.GetBoolean() &&
                    (args.TryGetProperty("parameter_names", out _) || args.TryGetProperty("populated_only", out _)))
                    throw new ArgumentException("Omit include_parameters=false when requesting parameter values.");
            }),
        new("list_family_types", "List loaded and system family types, including walls and floors. Use local category names or OST_ keys. Name filters are case insensitive.",
            """
            {"type":"object","properties":{
              "category_names":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"string","minLength":1}},
              "family_name_contains":{"type":"string"},
              "type_name_contains":{"type":"string"},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":500}
            },"additionalProperties":false}
            """),
        new("list_schedules", "List schedules and sheet placements, optionally by schedule name or fragment.",
            """
            {"type":"object","properties":{
              "schedule_name":{"type":"string"},
              "exact_match":{"type":"boolean"},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":500}
            },"additionalProperties":false}
            """),
        new("get_schedule_info", "Read schedule fields, headings, filters, sort order, hidden status and sheet placements. Filter numbers use internal units. Supply schedule_id or a unique schedule_name.",
            """
            {"type":"object","properties":{
              "schedule_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "schedule_name":{"type":"string","minLength":1},
              "exact_match":{"type":"boolean"}
            },"additionalProperties":false}
            """),
        new("list_schedule_available_fields", "Find fields Revit offers for a schedule and see which are in use. Supply schedule_id or a unique schedule_name. Filter by field name with name_contains.",
            """
            {"type":"object","properties":{
              "schedule_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "schedule_name":{"type":"string","minLength":1},"exact_match":{"type":"boolean"},
              "name_contains":{"type":"string","minLength":1},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},"limit":{"type":"integer","minimum":1,"maximum":250}
            },"additionalProperties":false}
            """),
        new("compare_schedule_fields", "Compare two schedules by column position, including hidden fields. Reports field, heading and visibility differences. Does not compare rows, quantities or formulas.",
            """
            {"type":"object","properties":{
              "schedule_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "other_schedule_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},"limit":{"type":"integer","minimum":1,"maximum":250}
            },"required":["schedule_id","other_schedule_id"],"additionalProperties":false}
            """),
        new("get_schedule_rows", "Read formatted cells by schedule_id or unique schedule_name. Rows can include headings, totals and blanks. Use summarize_elements for instance counts. Offset starts at zero. Pass column_indices in the desired order.",
            """
            {"type":"object","properties":{
              "schedule_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "schedule_name":{"type":"string","minLength":1},
              "exact_match":{"type":"boolean"},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "max_rows":{"type":"integer","minimum":1,"maximum":500},
              "column_indices":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"integer","minimum":0,"maximum":2147483647}}
            },"additionalProperties":false}
            """),
        new("capture_revit_view", "Export a PNG without switching views. active fits a view or close-up. visible captures the active zoom only. Pass frame_id to map_view_elements for a point or region. Without it, inspect the image only. 3d creates a temporary isometric. On a sheet, pass placement IDs from get_sheet_layout in focus_ids to read printed details. Focus IDs also crop plans, sections, elevations and 3D views. For close-ups, use hide_annotations=false to retain labels. Use a dimension or tag in its own view to retain labels automatically.",
            """
            {"type":"object","properties":{
              "capture":{"type":"string","enum":["active","visible","3d","both"],"default":"active"},
              "view_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},"view_name":{"type":"string","minLength":1,"maxLength":256},
              "hide_annotations":{"type":"boolean"},"margin_ft":{"type":"number","minimum":0,"maximum":500},
              "focus_ids":{"type":"array","minItems":1,"maxItems":500,"items":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19}},
              "pixel_size":{"type":"integer","minimum":256,"maximum":2048,"default":1200}
            },"additionalProperties":false}
            """)
    ];
}
