using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static IEnumerable<BimOperation> ProWorkflowTools()
    {
        const string topic = "bim_project";

        var coordinates = new Dictionary<string, object>
        {
            ["internal_points_ft"] = Many(Point, 100),
            ["shared_points_ft"] = Many(Point, 100)
        };
        yield return Op(topic, "get_project_coordinates",
            "Reads Project Base Point, Survey Point, Active Project Location (E/W, N/S, elevation, angle to True North), Site Location (lat/lon, time zone, place name), and optionally transforms supplied internal_points_ft to shared coordinates or shared_points_ft to internal coordinates.",
            coordinates);

        var worksetDetails = ViewFields(new() { ["include_element_counts"] = Flag });
        yield return Op(topic, "get_workset_details",
            "Lists detailed user workset info (open, editable, owner, default, element counts, and visibility in an optional view) for workshared projects.",
            worksetDetails);

        yield return Op(topic, "create_workset",
            "Create a user workset in a workshared project. Revit can assign a different workset_id on commit.",
            new() { ["name"] = Str(128) }, ["name"], BimAction.Preview);

        var elementWorkset = Targets();
        elementWorkset.Add("workset_id", Int(0, int.MaxValue));
        elementWorkset.Add("workset_name", Str(128));
        elementWorkset.Add("skip_read_only", Flag);
        yield return Op(topic, "set_element_workset",
            "Assigns target elements to an existing user workset by workset_id or exact workset_name in a workshared project. Checks editability and verifies readback. Set skip_read_only=true to skip elements whose workset parameter is read-only or unavailable instead of aborting the batch.",
            elementWorkset, action: BimAction.Preview, check: args =>
            {
                CheckTargets(args);
                bool byId = args.TryGetProperty("workset_id", out _);
                bool byName = args.TryGetProperty("workset_name", out var name);
                if (byId == byName)
                    throw new ArgumentException("Supply either workset_id or workset_name, not both.");
                if (byName && string.IsNullOrWhiteSpace(name.GetString()))
                    throw new ArgumentException("workset_name must be nonblank.");
            });

        var elementPhase = Targets();
        elementPhase.Add("created_phase_id", NonnegativeId);
        elementPhase.Add("demolished_phase_id", NonnegativeId);
        elementPhase.Add("clear_demolished", Flag);
        yield return Op(topic, "set_element_phase",
            "Updates Phase Created and/or Phase Demolished on target elements (use clear_demolished=true to set Phase Demolished to None). Verifies readback.",
            elementPhase, action: BimAction.Preview, check: args =>
            {
                CheckTargets(args);
                bool hasCreated = args.TryGetProperty("created_phase_id", out _);
                bool hasDemolished = args.TryGetProperty("demolished_phase_id", out _);
                bool clear = args.TryGetProperty("clear_demolished", out var clearValue) && clearValue.GetBoolean();
                if (hasDemolished && clear)
                    throw new ArgumentException("Use either demolished_phase_id or clear_demolished=true, not both.");
                if (!hasCreated && !hasDemolished && !clear)
                    throw new ArgumentException("Specify created_phase_id, demolished_phase_id, or clear_demolished=true.");
            });

        var links = Page();
        links.Add("include_element_counts", Flag);
        yield return Op(topic, "inspect_revit_links",
            "Inspects all Revit link types and instances: saved path, path type, loaded state, nested status, room-bounding flag, pinned state, instance transforms, and linked element counts when loaded.",
            links);

        var audit = new Dictionary<string, object>
        {
            ["max_issues_per_group"] = Int(1, 100),
            ["check_duplicate_marks_categories"] = Many(Str(), 20),
            ["include_unused_families"] = Flag
        };
        yield return Op(topic, "audit_model_health",
            "Fast deterministic BIM health audit reporting grouped warnings by severity, unplaced and unenclosed rooms, imported vs linked CAD instances, in-place families, unplaced views, unused loaded families/types, link health, duplicate marks and room numbers (doors, windows and rooms by default), and worksharing/central summary.",
            audit);
    }
}
