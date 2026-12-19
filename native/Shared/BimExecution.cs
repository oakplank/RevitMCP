using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static IEnumerable<BimOperation> ExecutionTools()
    {
        const string topic = "bim_project";
        var journal = Page();
        journal.Add("preview_token", Str(64));
        journal.Add("operation", Str(80));
        journal.Add("only_with_new_warnings", Flag);
        yield return Op(topic, "get_execution_journal",
            "Reads this Revit session's commit receipt journal for the active document. Use after a reconnect, timeout, or long autonomous sequence to verify whether a commit or preview_token succeeded, inspect created/changed/deleted counts, and see any new Revit warnings introduced.",
            journal);
        yield return Op(topic, "snapshot_model_state",
            "Captures a lightweight, deterministic read-only fingerprint of specified categories, element IDs, parameters, materials, and/or document warnings into a session snapshot handle. Later pass snapshot_id to diff_model_state to prove that only intended elements changed and unrelated elements remained untouched.",
            new()
            {
                ["label"] = Str(120),
                ["category_names"] = Many(Str(50), 50),
                ["element_ids"] = Many(Id, 5000),
                ["parameter_names"] = Many(Str(50), 50),
                ["include_locations"] = Flag,
                ["include_materials"] = Flag,
                ["include_warnings"] = Flag,
                ["view_id"] = Id
            }, check: args =>
            {
                bool categories = args.TryGetProperty("category_names", out _);
                bool elements = args.TryGetProperty("element_ids", out _);
                bool warnings = args.TryGetProperty("include_warnings", out var include) && include.GetBoolean();
                if (!categories && !elements && !warnings)
                    throw new ArgumentException("Supply category_names, element_ids, or include_warnings=true.");
            });
        yield return Op(topic, "diff_model_state",
            "Compares the current Revit model against a previously captured snapshot_id (from snapshot_model_state). Reports added/removed elements, exact per-element type/location/parameter/material changes, warning deltas, and checks whether any element outside allowed_changed_ids was modified.",
            new()
            {
                ["snapshot_id"] = Str(64),
                ["allowed_changed_ids"] = Many(Id, 5000, 0),
                ["max_diffs"] = Int(1, 500)
            }, ["snapshot_id"]);
    }
}
