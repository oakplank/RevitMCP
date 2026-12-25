using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static object Value => new { type = new[] { "string", "integer", "number", "boolean" }, maxLength = 16_384 };
    private static string[] QuantityUnits => ["mm", "cm", "m", "in", "ft", "m2", "ft2", "m3", "ft3"];
    private static object Units => One(["internal", .. QuantityUnits, "deg", "rad", "display"]);

    private static IEnumerable<BimOperation> ParameterTools()
    {
        const string topic = "bim_parameters";
        var list = Page();
        list.Add("element_id", Id);
        list.Add("name_contains", Str());
        list.Add("include_type_parameters", Flag);
        list.Add("writable_only", Flag);
        list.Add("populated_only", Flag);
        yield return Op(topic, "list_element_parameters",
            "Find exact parameter keys, owner IDs, raw and formatted values, data types, shared GUIDs and write access. Type owners are separate.",
            list, ["element_id"]);
        var edit = Targets();
        var one = new Dictionary<string, object>
        {
            ["parameter_name"] = Str(), ["new_value"] = Value, ["unit"] = Units,
            ["expected_value"] = new { type = new[] { "string", "number", "boolean", "null" }, maxLength = 16_384 }
        };
        foreach (var pair in one) edit.Add(pair.Key, pair.Value);
        one.Add("element_id", Id);
        edit.Add("updates", Many(Obj(one, "element_id", "parameter_name", "new_value"), 2000));
        edit.Add("allow_type_edit", Flag);
        edit.Add("max_results", Int(1, 500));
        yield return Op(topic, "update_element_parameters",
            "Set one parameter on targets or supply individual updates. Use exact name, built-in key, GUID or id:<parameter_id>. Use an explicit unit for doubles or unit=display with formatted text. expected_value always checks the raw old value in internal units, e.g. feet for length. unit applies to new_value only. Type writes need an explicit type ID and allow_type_edit=true. max_results limits displayed updates only.",
            edit, action: BimAction.Preview, check: args =>
            {
                if (!args.TryGetProperty("updates", out _))
                {
                    CheckTargets(args);
                    if (!args.TryGetProperty("parameter_name", out _) || !args.TryGetProperty("new_value", out _))
                        throw new ArgumentException("Provide parameter_name and new_value.");
                }
                else if (args.EnumerateObject().Any(p => !PreviewField(p.Name) && p.Name is not ("updates" or "allow_type_edit" or "max_results")))
                    throw new ArgumentException("Use updates alone, without bulk targets or values.");
            });

        var sync = Targets();
        sync.Add("source_parameters", Many(Str(), 32));
        sync.Add("target_parameter", Str());
        sync.Add("target_policy", One("missing_only", "overwrite_all"));
        sync.Add("conflict_policy", One("skip", "use_first", "error"));
        sync.Add("include_type_parameters", Flag);
        sync.Add("ignored_source_values", Many(Str(2048), 100));
        sync.Add("max_results", Int(1, 500));
        yield return Op(topic, "sync_element_parameter_values",
            "Copy the first populated source to each instance. Default keeps populated targets and skips conflicting sources. Type fallback is read-only and opt-in. Text targets use display values. Other targets need matching storage and data type.",
            sync, ["source_parameters", "target_parameter"], BimAction.Preview, CheckTargets);
    }
}
