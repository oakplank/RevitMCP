using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static object Point => Many(Num(), 3, 3);
    private static Dictionary<string, object> DeleteFields(Dictionary<string, object> fields)
    {
        fields.Add("max_count", Int(1, 500));
        fields.Add("expected_dependent_ids", Many(Id, 500));
        fields.Add("unpin_before_delete", Flag);
        return fields;
    }

    private static IEnumerable<BimOperation> ElementTools()
    {
        const string topic = "bim_elements";
        var valid = Targets(true);
        valid.Add("name_contains", Str());
        yield return Op(topic, "list_compatible_types", "List types Revit permits for every target. Filter by type or family name.", valid, check: CheckTargets);

        var duplicate = Targets();
        duplicate.Add("source_type_id", Id);
        duplicate.Add("new_type_name", Str());
        duplicate.Add("apply_to_elements", Flag);
        yield return Op(topic, "duplicate_element_type",
            "Duplicate an existing loaded type to create a new type. With apply_to_elements=true, assign it only to the specified instances of the source type.",
            duplicate, ["source_type_id", "new_type_name"], BimAction.Preview, args =>
            {
                if (args.TryGetProperty("apply_to_elements", out var apply) && apply.GetBoolean()) CheckTargets(args);
                else if (args.EnumerateObject().Any(t => t.Name is "element_ids" or "result_handle" or "use_active_selection"))
                    throw new ArgumentException("Use apply_to_elements=true to supply targets.");
            });
        yield return Op(topic, "rename_element_type", "Rename a type in place. Affects all instances of the type.",
            new() { ["type_id"] = Id, ["new_type_name"] = Str() }, ["type_id", "new_type_name"], BimAction.Preview);
        var change = Targets();
        change.Add("target_type_id", Id);
        change.Add("current_type_id", Id);
        yield return Op(topic, "change_element_type",
            "Change the type in place. Optional current_type_id asserts the prior type. Refuses operations that would replace element identities.",
            change, ["target_type_id"], BimAction.Preview, CheckTargets);
        foreach (var op in new[] { "move_elements", "copy_elements" })
        {
            var fields = Targets();
            fields.Add("offset_ft", Point);
            yield return Op(topic, op, (op == "move_elements" ? "Move" : "Copy") +
                " targets by [dx,dy,dz] in model feet. Review any affected hosts or dependent elements.",
                fields, ["offset_ft"], BimAction.Preview, CheckTargets);
        }
        var rotate = Targets();
        rotate.Add("pivot_ft", Point);
        rotate.Add("degrees", Num(-360, 360));
        yield return Op(topic, "rotate_elements", "Rotate about the vertical axis through pivot_ft [x,y,z] in model feet. Positive is counterclockwise in plan.",
            rotate, ["pivot_ft", "degrees"], BimAction.Preview, CheckTargets);
        var flip = Targets();
        flip.Add("hand_flipped", Flag);
        flip.Add("facing_flipped", Flag);
        yield return Op(topic, "orient_family_instances",
            "Set the desired hand or facing flip flags of doors, windows or other flippable instances. Returns measured orientation axes. Verify the family convention with a capture.",
            flip, action: BimAction.Preview, check: CheckTargets);
        var pin = Targets();
        pin.Add("pinned", Flag);
        yield return Op(topic, "set_element_pinned", "Set pinned state. Group members are protected.", pin, ["pinned"], BimAction.Preview, CheckTargets);
        yield return Op(topic, "delete_elements",
            "Preview exact deletions. Additional dependents block the commit until you explicitly list every expected_dependent_id in expected_dependent_ids. max_count includes dependents and defaults to 20. Protects views, types, levels, grids, links, groups and pinned elements.",
            DeleteFields(Targets()), action: BimAction.Preview, check: CheckTargets);
        yield return Op(topic, "clear_selection", "Clear the Revit selection immediately.", new(), action: BimAction.Ui);
    }
}
