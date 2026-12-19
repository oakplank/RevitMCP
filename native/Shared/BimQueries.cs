using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static Dictionary<string, object> QueryFields(int limit) => new()
    {
        ["category_name"] = Str(), ["level_name"] = Str(), ["level_id"] = Id, ["view_id"] = Id,
        ["offset"] = Int(0, int.MaxValue), ["limit"] = Int(1, limit),
        ["workset_id"] = Int(0, int.MaxValue), ["design_option_id"] = Id, ["main_model_only"] = Flag,
        ["phase_id"] = Id, ["has_phase_parameters"] = Flag, ["phase_statuses"] = Many(One("new", "existing", "demolished", "temporary", "past", "future"), 6),
        ["conditions"] = Many(Obj(new()
        {
            ["parameter_name"] = Str(), ["source"] = One("instance", "type", "auto"),
            ["operator"] = One("equals", "not_equals", "contains", "starts_with", "ends_with",
                "gt", "gte", "lt", "lte", "missing", "blank", "ambiguous", "populated"),
            ["value"] = new { type = new[] { "string", "number" }, maxLength = 2048 },
            ["case_sensitive"] = Flag, ["unit"] = Units
        }, "parameter_name", "operator"), 20),
        ["match"] = One("all", "any")
    };

    private const string QueryHelp = " Use an exact category or OST_ key. conditions default to match=all, instance first then type if missing. Text compares display values. Numeric comparisons need unit, e.g. 900 mm. Use two conditions for a range. For project scope IDs see get_project_context. Pair phase_id with phase_statuses. Wall counts can include door infills. has_phase_parameters=true requires independent phase fields.";

    internal static ToolSpec InstanceQuery(bool summary)
    {
        var properties = QueryFields(summary ? 250 : 500);
        if (summary)
        {
            properties.Add("group_by", One("type", "level", "parameter"));
            properties.Add("parameter_name", Str());
        }
        else
        {
            properties.Add("store", Flag);
            properties.Add("parameter_names", Many(Str(), 50));
            properties.Add("where", Obj(new()
            {
                ["parameter_name"] = Str(), ["state"] = One("value", "missing", "blank", "ambiguous"), ["value"] = Str(16384)
            }, "parameter_name", "state"));
        }
        return new(summary ? "summarize_elements" : "filter_elements",
            (summary ? "Count instances by type (default), level or parameter. For group_by=parameter supply parameter_name. Missing, blank and ambiguous are separate. Pages count groups."
                : "Find instances. Set store=true for a handle covering every page. parameter_names reads typed values. where drills into one exact summary group. State value takes a displayed string.") + QueryHelp,
            JsonSerializer.Serialize(Obj(properties, "category_name")), ValidateQuery);
    }

    private static void ValidateQuery(JsonElement args)
    {
        if (args.TryGetProperty("phase_id", out _) != args.TryGetProperty("phase_statuses", out _))
            throw new ArgumentException("Supply both phase_id and phase_statuses. A phase alone does not specify what to count.");
        if (args.TryGetProperty("design_option_id", out _) &&
            args.TryGetProperty("main_model_only", out var main) && main.GetBoolean())
            throw new ArgumentException("Use either main_model_only=true or design_option_id.");
        if (args.TryGetProperty("where", out var where))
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
            if (op is "blank" or "missing" or "ambiguous" or "populated")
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
