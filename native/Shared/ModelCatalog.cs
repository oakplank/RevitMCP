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
        new("list_views", "List views and sheets, excluding templates. Filter by a name fragment or an exact Revit ViewType such as FloorPlan or DrawingSheet.",
            """
            {"type":"object","properties":{
              "name_contains":{"type":"string"},
              "view_type":{"type":"string"},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":500}
            },"additionalProperties":false}
            """),
        new("list_sheets", "List sheets with view and schedule placement counts. Filter by sheet_number or name_contains. Set include_contents for placed view and schedule IDs and names.",
            """
            {"type":"object","properties":{
              "sheet_number":{"type":"string","minLength":1},"name_contains":{"type":"string","minLength":1},
              "include_contents":{"type":"boolean"},"offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":100}
            },"additionalProperties":false}
            """),
        new("list_levels", "Read level IDs, names and elevations in feet, sorted by height. Use project_elevation_ft for model coordinates.",
            """{"type":"object","properties":{},"additionalProperties":false}"""),
        new("get_active_selection", "Read the current selection. Use store_elements to retain it.",
            """
            {"type":"object","properties":{
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":500}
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
        new("get_element_properties", "Use element_ids, result_handle or use_active_selection=true. Read type, host, position, parameters and room measurements with boundary loops. " +
            "Use exact local names or BuiltInParameter keys. Named reads fall back to the type. Omit names for all parameters " +
            "on the element. Use populated_only to omit missing and blank parameters. Raw values use Revit internal units. Curves marked partial_geometry omit shape data.",
            """
            {"type":"object","properties":{
              "result_handle":{"type":"string","minLength":1,"maxLength":64},"use_active_selection":{"type":"boolean"},
              "populated_only":{"type":"boolean"},
              "element_ids":{"type":"array","minItems":1,"maxItems":5000,"items":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19}},
              "parameter_names":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"string","minLength":1}},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":500}
            },"additionalProperties":false}
            """, BimCatalog.CheckTargets),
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
        new("capture_revit_view", "Export a PNG without switching views. active uses the current or specified view. 3d creates a temporary isometric. On a sheet, pass placement IDs from get_sheet_layout in focus_ids to read printed details. Focus IDs also crop plans, sections, elevations and 3D views. Use hide_annotations=false to retain labels on a close-up.",
            """
            {"type":"object","properties":{
              "capture":{"type":"string","enum":["active","3d","both"],"default":"active"},
              "view_id":{"type":"integer","minimum":1},"view_name":{"type":"string","minLength":1,"maxLength":256},
              "hide_annotations":{"type":"boolean","default":true},"margin_ft":{"type":"number","minimum":0,"maximum":500},
              "focus_ids":{"type":"array","minItems":1,"maxItems":500,"items":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19}},
              "pixel_size":{"type":"integer","minimum":256,"maximum":2048,"default":1200}
            },"additionalProperties":false}
            """)
    ];
}
