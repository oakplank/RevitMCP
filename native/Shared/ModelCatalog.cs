using System.Text.Json;

namespace RevitMCP;

internal static class ModelCatalog
{
    // Validate before dispatch, including requests made from a compact topic.
    private static void ValidateFilter(JsonElement args)
    {
        if (!args.TryGetProperty("where", out var where)) return;
        if (string.IsNullOrWhiteSpace(where.GetProperty("parameter_name").GetString()))
            throw new ArgumentException("Provide a nonblank where.parameter_name.");
        bool supplied = where.TryGetProperty("value", out var value);
        if (where.GetProperty("state").ValueEquals("value") != supplied ||
            (supplied && string.IsNullOrWhiteSpace(value.GetString())))
            throw new ArgumentException("Use where.value only for state=value. Provide the exact nonblank display value.");
    }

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
        new("get_active_selection", "Read the current selection without changing it.",
            """
            {"type":"object","properties":{
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":500}
            },"additionalProperties":false}
            """),
        new("filter_elements", "Find instances by exact category name or OST_ key. Filter by view, level or a parameter group from summarize_elements. For where use a parameter_name and state. State value requires the exact displayed value. Other states omit value. Supply parameter_names to read typed values.",
            """
            {"type":"object","properties":{
              "category_name":{"type":"string","minLength":1},
              "level_name":{"type":"string","minLength":1},
              "level_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "view_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "where":{"type":"object","properties":{
                "parameter_name":{"type":"string","minLength":1},
                "state":{"type":"string","enum":["value","missing","blank","ambiguous"]},
                "value":{"type":"string","minLength":1}
              },"required":["parameter_name","state"],"additionalProperties":false},
              "parameter_names":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"string","minLength":1}},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":500}
            },"required":["category_name"],"additionalProperties":false}
            """, ValidateFilter),
        new("summarize_elements", "Count instances by type, level or a parameter's displayed value. For group_by=parameter supply parameter_name. Missing, blank and ambiguous values are separate. Pages count groups, not instances.",
            """
            {"type":"object","properties":{
              "category_name":{"type":"string","minLength":1},"level_name":{"type":"string","minLength":1},
              "level_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "view_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "group_by":{"type":"string","enum":["type","level","parameter"],"default":"type"},
              "parameter_name":{"type":"string","minLength":1},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},"limit":{"type":"integer","minimum":1,"maximum":250}
            },"required":["category_name"],"additionalProperties":false}
            """),
        new("list_model_warnings", "Read Revit document warnings, severity and affected element IDs. Optionally filter by description or one affected ID.",
            """
            {"type":"object","properties":{
              "contains":{"type":"string","minLength":1},"element_id":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},"limit":{"type":"integer","minimum":1,"maximum":100}
            },"additionalProperties":false}
            """),
        new("get_element_properties", "Read type, host, position, parameters and room measurements with boundary loops. " +
            "Use exact local names or BuiltInParameter keys. Named reads fall back to the type. Omit names for all parameters " +
            "on the element. Raw values use Revit internal units. Curves marked partial_geometry omit shape data.",
            """
            {"type":"object","properties":{
              "element_ids":{"type":"array","minItems":1,"maxItems":5000,"items":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19}},
              "parameter_names":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"string","minLength":1}},
              "offset":{"type":"integer","minimum":0,"maximum":2147483647},
              "limit":{"type":"integer","minimum":1,"maximum":500}
            },"required":["element_ids"],"additionalProperties":false}
            """),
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
        new("capture_revit_view", "Export the active view, a temporary isometric 3D view, or both as PNG. Focus IDs crop the temporary 3D view and active plan copy. Other active views export unchanged.",
            """
            {"type":"object","properties":{
              "capture":{"type":"string","enum":["active","3d","both"],"default":"active"},
              "focus_ids":{"type":"array","minItems":1,"maxItems":500,"items":{"type":["integer","string"],"minimum":1,"minLength":1,"maxLength":19}},
              "pixel_size":{"type":"integer","minimum":256,"maximum":2048,"default":1200}
            },"additionalProperties":false}
            """)
    ];
}
