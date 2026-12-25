using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static Dictionary<string, object> QueryFields(int limit) => new()
    {
        ["category_name"] = WithHelp(Str(), "One exact category name or key. Examples include OST_Doors, OST_PipeCurves for rigid pipes and OST_DuctCurves for rigid ducts."),
        ["level_name"] = Str(), ["level_id"] = Id, ["level_ids"] = Many(Id, 128), ["view_id"] = Id,
        ["level_parameter"] = WithHelp(Str(), "Filter or group by an instance level parameter instead of assigned LevelId. For beams use INSTANCE_REFERENCE_LEVEL_PARAM."),
        ["without_level"] = WithHelp(Flag, "Only unassigned elements. Omit other level IDs and names."), ["type_id"] = Id,
        ["offset"] = Int(0, int.MaxValue), ["limit"] = Int(1, limit),
        ["workset_id"] = Int(0, int.MaxValue), ["design_option_id"] = Id, ["main_model_only"] = WithHelp(Flag, "Exclude every design option. Leave unset to include all options. The query uses the host unless you select a link."),
        ["primary_design_only"] = WithHelp(Flag, "Include the main model and primary design options."),
        ["phase_id"] = WithHelp(NonnegativeId, "Use a phase ID from get_project_context and supply phase_statuses."),
        ["has_phase_parameters"] = WithHelp(Flag, "True requires independent phase fields."),
        ["phase_statuses"] = Many(One("new", "existing", "demolished", "temporary", "past", "future"), 6),
        ["conditions"] = WithHelp(Many(Obj(new()
        {
            ["parameter_name"] = Str(), ["source"] = One("instance", "type", "auto"),
            ["operator"] = One("equals", "not_equals", "contains", "starts_with", "ends_with",
                "gt", "gte", "lt", "lte", "missing", "blank", "blank_or_missing", "ambiguous", "populated"),
            ["value"] = new { type = new[] { "string", "number" }, maxLength = 2048 },
            ["case_sensitive"] = Flag, ["unit"] = Units
        }, "parameter_name", "operator"), 20),
            "Defaults to match=all, instance first then type if missing. Use two conditions for a range. Text compares display values. Duplicate names must agree. For numeric comparisons use a unique key and unit, e.g. DOOR_WIDTH gte 900 mm. Use blank_or_missing for either unset state. Missing means no parameter. Blank means no value. Check condition_exclusions and matched_zeros per condition. One element can count in several conditions."),
        ["tag_status"] = WithHelp(One("all", "untagged", "tagged", "not_shown", "multiple"),
            "Use view_id or host_view_id for a link. Untagged has no matching tag. Tagged includes hidden tags. Not_shown has matching tags but none shown. Multiple has several shown."),
        ["tag_type_id"] = WithHelp(Id, "Restrict tag_status to this host tag type. Use list_annotation_types."),
        ["match"] = One("all", "any")
    };

    private static object TableColumns => new
    {
        type = "object", minProperties = 1, maxProperties = 24, propertyNames = Str(),
        description = "Compact rows instead of parameter_names. Map parameter keys to units, e.g. {\"ALL_MODEL_MARK\":\"display\",\"DOOR_WIDTH\":\"mm\",\"FIRE_RATING\":\"display\"}. Null means missing, empty string means blank. Check page_fields for zero and ambiguous values.",
        additionalProperties = Units
    };

    private const string QueryHelp = " Unscoped queries include design alternatives. Wall counts can include door infills. Check condition_exclusions. See get_project_context for scope IDs.";

    private static void GroupCriteria(Dictionary<string, object> properties)
    {
        var condition = Obj(new()
        {
            ["parameter_name"] = Str(), ["state"] = One("value", "missing", "blank", "ambiguous"), ["value"] = Str(16384)
        }, "parameter_name", "state");
        properties.Add("where", condition);
        properties.Add("where_all", new
        {
            type = "object", minProperties = 2, maxProperties = 6, propertyNames = Str(),
            description = "Copy a group from summarize_elements. Keys are parameter names. Each value is an exact display string or a state object.",
            additionalProperties = new
            {
                type = new[] { "string", "object" }, minLength = 1, maxLength = 16384,
                properties = new { state = One("blank", "missing", "ambiguous") },
                required = new[] { "state" }, additionalProperties = false
            }
        });
    }

    internal static ToolSpec InstanceQuery(bool summary)
    {
        var properties = QueryFields(summary ? 250 : 500);
        properties.Add("result_handle", Str(64));
        var recorded = new { type = new[] { "string", "null" }, maxLength = 16384 };
        properties.Add("where_change", Obj(new()
        {
            ["snapshot_id"] = Str(32, 32), ["field"] = Str(128), ["before"] = recorded, ["after"] = recorded
        }, "snapshot_id", "field", "before", "after"));
        if (summary)
        {
            properties["limit"] = Int(0, 250);
            properties.Add("link_instance_id", Id);
            properties.Add("host_view_id", Id);
            properties.Add("group_by", One("type", "level", "parameter"));
            properties.Add("measures", new
            {
                type = "object", minProperties = 1, maxProperties = 6, propertyNames = Str(),
                description = "Measure each match, e.g. {\"ROOM_AREA\":\"m2\"} for rooms or {\"CURVE_ELEM_LENGTH\":\"m\"} for pipes. For framing use STRUCTURAL_FRAME_CUT_LENGTH for cut length or INSTANCE_LENGTH_PARAM for system length. Top-level totals cover all groups, even with limit=0. A null sum means no complete total. Check subtotal, measured, missing, blank, zero and measure_suggestions.",
                additionalProperties = One(QuantityUnits)
            });
            properties.Add("parameter_name", WithHelp(Str(), "Grouping field for group_by=parameter. For pipe system type use RBS_PIPING_SYSTEM_TYPE_PARAM."));
            properties.Add("parameter_names", Many(Str(), 6, 2));
        }
        else
        {
            properties["limit"] = Int(0, 500);
            FilterFields(properties);
            properties.Add("store", Flag);
            properties.Add("parameter_names", Many(Str(), 50));
            properties.Add("table", TableColumns);
            GroupCriteria(properties);
        }
        return new(summary ? "summarize_elements" : "filter_elements",
            (summary ? "Count instances or total length, area and volume for a quantity takeoff by type (default), level or parameter. " : "Find instances by category, level, tag status or parameter value. ") +
            "Supply category_name, result_handle or where_change from diff_model_state. Scopes intersect. " +
            (summary ? "For one link use link_instance_id, optional host_view_id and the link's own level and type IDs. For group_by=parameter supply parameter_name, or use parameter_names alone to group by 2 to 6 displayed values together. Copy where_all into filter_elements or get_linked_elements with the same scope. Missing, blank and ambiguous are separate. Pages count groups."
                : SetHelp + " Use table for compact rows (default 50) in chosen units or parameter_names for full metadata. Excludes linked documents. Use where for one exact parameter group or where_all from summarize_elements for a combination. State value takes a displayed string." + FilterHelp) + QueryHelp,
            JsonSerializer.Serialize(Obj(properties)), args =>
            {
                ValidateQuery(args);
                if (!summary || !args.TryGetProperty("parameter_names", out var names)) return;
                if (args.TryGetProperty("parameter_name", out _) ||
                    args.TryGetProperty("group_by", out var group) && !group.ValueEquals("parameter"))
                    throw new ArgumentException("Use parameter_names by itself for a multiple-parameter count.");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var name in names.EnumerateArray())
                {
                    var key = name.GetString()!.Trim();
                    if (key.Length == 0 || !seen.Add(key))
                        throw new ArgumentException("Use distinct nonblank parameter_names.");
                }
            });
    }

    private static void ValidateQuery(JsonElement args)
    {
        if (!args.TryGetProperty("category_name", out _) && !args.TryGetProperty("result_handle", out _) &&
            !args.TryGetProperty("where_change", out _))
            throw new ArgumentException("Supply category_name, result_handle or where_change.");
        if (args.TryGetProperty("link_instance_id", out _) && (args.TryGetProperty("result_handle", out _) ||
            args.TryGetProperty("view_id", out _) || args.TryGetProperty("where_change", out _)))
            throw new ArgumentException("A linked query cannot use view_id, a stored set or a snapshot. To scope the link by a host view use host_view_id.");
        bool link = args.TryGetProperty("link_instance_id", out _);
        if (!link && args.TryGetProperty("host_view_id", out _))
            throw new ArgumentException("Use view_id for the host. host_view_id requires link_instance_id.");
        if (args.TryGetProperty("tag_type_id", out _) && !args.TryGetProperty("tag_status", out _))
            throw new ArgumentException("Supply tag_status with tag_type_id. Use tag_status=all for counts.");
        if (args.TryGetProperty("tag_status", out _) && !args.TryGetProperty(link ? "host_view_id" : "view_id", out _))
            throw new ArgumentException(link ? "Supply host_view_id to check host tags on this link." : "Supply view_id to check tags.");
        int levels = (args.TryGetProperty("level_id", out _) ? 1 : 0) + (args.TryGetProperty("level_ids", out _) ? 1 : 0)
            + (args.TryGetProperty("level_name", out _) ? 1 : 0);
        if (args.TryGetProperty("without_level", out var unassigned) && unassigned.GetBoolean()) levels++;
        if (levels > 1) throw new ArgumentException("Choose level_ids, level_id, level_name or without_level.");
        if (args.TryGetProperty("level_parameter", out var basis) && (string.IsNullOrWhiteSpace(basis.GetString()) ||
            levels == 0 && !(args.TryGetProperty("group_by", out var by) && by.ValueEquals("level"))))
            throw new ArgumentException("Use a nonblank level_parameter with a level filter or group_by=level.");
        if (args.TryGetProperty("measures", out var measures))
        {
            foreach (var measure in measures.EnumerateObject())
                if (measure.Name.Length is 0 or > 256 || measure.Name.Trim() != measure.Name)
                    throw new ArgumentException("Use nonblank parameter keys in measures.");
        }
        if (args.TryGetProperty("table", out var table))
        {
            if (args.TryGetProperty("parameter_names", out _) || args.TryGetProperty("include_bounds", out var bounds) && bounds.GetBoolean())
                throw new ArgumentException("Omit parameter_names and include_bounds when requesting a table.");
            foreach (var column in table.EnumerateObject())
                if (column.Name.Length is 0 or > 256 || column.Name.Trim() != column.Name ||
                    column.Name is "element_id" or "type_id" or "level_id" or "linked_element_id" or "linked_level_id" or "linked_type_id" or "phase_status")
                    throw new ArgumentException("Use a nonblank parameter key distinct from built-in table columns.");
        }
        if (args.TryGetProperty("phase_id", out _) != args.TryGetProperty("phase_statuses", out _))
            throw new ArgumentException("Supply both phase_id and phase_statuses. A phase alone does not specify what to count.");
        bool main = args.TryGetProperty("main_model_only", out var mainFlag) && mainFlag.GetBoolean();
        bool primary = args.TryGetProperty("primary_design_only", out var primaryFlag) && primaryFlag.GetBoolean();
        if (main && primary || (main || primary) && args.TryGetProperty("design_option_id", out _))
            throw new ArgumentException("Choose one scope: main_model_only, primary_design_only or design_option_id.");
        if (args.TryGetProperty("where_all", out var criteria))
        {
            if (args.TryGetProperty("where", out _)) throw new ArgumentException("Use where or where_all, not both.");
            foreach (var field in criteria.EnumerateObject())
                if (field.Name.Length is 0 or > 256 || field.Name.Trim() != field.Name ||
                    field.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(field.Value.GetString()))
                    throw new ArgumentException("Copy the names, display values and blank states from where_all exactly.");
        }
        else if (args.TryGetProperty("where", out var field)) ValidateGroup(field);

        static void ValidateGroup(JsonElement where)
        {
            if (string.IsNullOrWhiteSpace(where.GetProperty("parameter_name").GetString()))
                throw new ArgumentException("Provide a nonblank where.parameter_name.");
            bool supplied = where.TryGetProperty("value", out var value);
            if (where.GetProperty("state").ValueEquals("value") != supplied ||
                (supplied && string.IsNullOrWhiteSpace(value.GetString())))
                throw new ArgumentException("Use where.value only for state=value. Provide the exact nonblank display value.");
        }
        if (!args.TryGetProperty("conditions", out var rows))
        {
            if (args.TryGetProperty("match", out _)) throw new ArgumentException("Use match only with conditions.");
            return;
        }
        foreach (var row in rows.EnumerateArray())
        {
            if (string.IsNullOrWhiteSpace(row.GetProperty("parameter_name").GetString()))
                throw new ArgumentException("Provide a nonblank parameter_name in each condition.");
            var op = row.GetProperty("operator").GetString();
            bool hasUnit = row.TryGetProperty("unit", out var unit);
            bool hasValue = row.TryGetProperty("value", out var input);
            bool hasCase = row.TryGetProperty("case_sensitive", out _);
            if (op is "blank" or "missing" or "blank_or_missing" or "ambiguous" or "populated")
            {
                if (hasUnit || hasValue || hasCase) throw new ArgumentException($"Omit value, unit and case_sensitive with {op}.");
                continue;
            }
            if (!hasValue || input.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(input.GetString()))
                throw new ArgumentException($"Supply a nonblank value for {op}.");
            if (hasUnit)
            {
                if (op is "contains" or "starts_with" or "ends_with" || hasCase ||
                    unit.ValueEquals("display") != (input.ValueKind == JsonValueKind.String))
                    throw new ArgumentException("Use display for formatted measurements or a number and a compatible unit for numeric comparisons.");
            }
            else if (input.ValueKind == JsonValueKind.Number || op is "gt" or "gte" or "lt" or "lte")
                throw new ArgumentException("Numeric comparisons require an explicit unit. Use internal for integer values.");
        }
    }
}
