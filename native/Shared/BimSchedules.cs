using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static Dictionary<string, object> ScheduleKind() => new()
    {
        ["schedule_kind"] = One("regular", "material_takeoff", "key", "sheets", "views", "multi_category"),
        ["category_name"] = Str()
    };

    private static object FieldSpec(bool add)
    {
        var properties = new Dictionary<string, object>
        {
            ["name"] = Str(), ["heading"] = Str(256, 0), ["hidden"] = Flag, ["width_mm"] = Num(1, 2000),
            ["alignment"] = One("Left", "Center", "Right"), ["display"] = One("Standard", "Totals", "Min", "Max", "MinMax")
        };
        if (add)
        {
            properties.Add("parameter_id", Int(int.MinValue, int.MaxValue));
            properties.Add("field_type", Str(64));
        }
        else properties.Add("field_id", Int(0, int.MaxValue));
        return new { type = new[] { "string", "object" }, minLength = 1, maxLength = 256, properties, additionalProperties = false };
    }

    private static Dictionary<string, object> ScheduleChanges(bool create = false)
    {
        var fields = create ? ScheduleKind() : new Dictionary<string, object> { ["schedule_id"] = Id };
        fields.Add(create ? "schedule_name" : "new_name", Str());
        fields.Add(create ? "fields" : "add_fields", Many(FieldSpec(true), 100));
        if (!create)
        {
            fields.Add("field_updates", Many(FieldSpec(false), 100));
            fields.Add("remove_fields", Many(Str(), 100));
            fields.Add("field_order", Many(Str(), 100));
        }
        fields.Add("filters", Many(Obj(new()
        {
            ["field"] = Str(),
            ["comparison"] = One("Equal", "NotEqual", "BeginsWith", "NotBeginsWith", "EndsWith", "NotEndsWith", "Contains",
                "NotContains", "GreaterThan", "GreaterThanOrEqual", "LessThan", "LessThanOrEqual", "HasParameter", "HasValue", "HasNoValue"),
            ["value"] = Value, ["element_id"] = Id, ["unit"] = Units
        }, "field", "comparison"), 8, 0));
        fields.Add("sort_fields", Many(Obj(new()
        {
            ["field"] = Str(), ["order"] = One("Ascending", "Descending"), ["show_header"] = Flag,
            ["show_footer"] = Flag, ["show_footer_count"] = Flag, ["blank_line"] = Flag
        }, "field"), 4, 0));
        fields.Add("settings", Obj(new()
        {
            ["itemized"] = Flag, ["show_headers"] = Flag, ["show_title"] = Flag, ["show_grid_lines"] = Flag,
            ["show_grand_total"] = Flag, ["show_grand_total_count"] = Flag, ["grand_total_title"] = Str(),
            ["include_linked_files"] = Flag, ["filter_by_sheet"] = Flag
        }));
        return fields;
    }

    private static IEnumerable<BimOperation> ScheduleTools()
    {
        const string topic = "bim_schedules";
        var audit = ScheduleKind();
        audit.Add("name_contains", Str());
        audit.Add("limit", Int(1, 200));
        audit.Add("offset", Int(0, int.MaxValue));
        yield return Op(topic, "audit_schedule_capabilities",
            "Probe native fields, filters, sorting and totals by category or schedule kind. A temporary schedule rolls back. Requires a writable project. Use category_name such as OST_Doors.",
            audit);
        yield return Op(topic, "compare_schedules",
            "Reconcile one overall schedule with releases by key fields. Instances (default) uses member IDs and raw quantities, ignoring display headers and grouping. Rows reads formatted values from temporary copies without headers or totals. Count is the default quantity for instances. Use quantity_field when grouped. Only use exact field names or unique headings common to all schedules.",
            new()
            {
                ["overall_schedule_id"] = Id, ["overall_schedule_name"] = Str(),
                ["release_schedule_ids"] = Many(Id, 30), ["release_schedule_names"] = Many(Str(), 30),
                ["release_schedule_name_contains"] = Str(), ["release_schedules_on_sheets_only"] = Flag,
                ["exclude_schedule_names"] = Many(Str(), 100), ["key_fields"] = Many(Str(), 10),
                ["quantity_field"] = Str(), ["basis"] = One("instances", "rows"),
                ["max_rows_per_schedule"] = Int(1, 50000), ["max_issues"] = Int(1, 500)
            }, ["key_fields"]);
        yield return Op(topic, "create_schedule",
            "Create a native schedule. Use category_name unless sheets, views or multi_category. fields accepts names or objects from audit_schedule_capabilities. Use Count for counts. Filter numbers with explicit unit for doubles, element_id for references.",
            ScheduleChanges(true), ["schedule_name", "fields"], BimAction.Preview);
        yield return Op(topic, "update_schedule",
            "Edit a schedule in place. Field selectors use exact names, unique headings or id:<field_id>. Omitted properties stay intact. filters and sort_fields each replace the whole list. [] clears it. field_order must include hidden fields.",
            ScheduleChanges(), ["schedule_id"], BimAction.Preview);
        yield return Op(topic, "duplicate_schedule",
            "Duplicate a schedule, preserving its fields and formulas, then optionally apply the same changes as update_schedule.",
            ScheduleChanges(), ["schedule_id", "new_name"], BimAction.Preview);
        yield return Op(topic, "delete_schedule",
            "Delete one schedule after reviewing all dependent placements. If dependent IDs are reported, include the exact expected_dependent_ids in a new preview.",
            DeleteFields(new() { ["schedule_id"] = Id }), ["schedule_id"], BimAction.Preview);
        yield return Op(topic, "split_schedule",
            "Split a schedule into equal segments (segment_count), explicit paper body heights in mm for the first N-1 segments (segment_heights_mm), or merge all segments back into one (merge_all=true). Remove existing placements before splitting or merging. Place individual segments with place_view_on_sheet and segment_index (0..N-1).",
            new()
            {
                ["schedule_id"] = Id,
                ["segment_count"] = Int(2, 20),
                ["segment_heights_mm"] = Many(Num(10, 5000), 19, 1),
                ["merge_all"] = Flag
            }, ["schedule_id"], BimAction.Preview, args =>
            {
                bool byCount = args.TryGetProperty("segment_count", out _);
                bool byHeights = args.TryGetProperty("segment_heights_mm", out _);
                bool hasMerge = args.TryGetProperty("merge_all", out var merge);
                bool doMerge = hasMerge && merge.GetBoolean();
                int modes = (byCount ? 1 : 0) + (byHeights ? 1 : 0) + (doMerge ? 1 : 0);
                if (modes != 1 || (hasMerge && !doMerge))
                    throw new ArgumentException("Supply exactly one of segment_count, segment_heights_mm or merge_all=true.");
            });
    }
}
