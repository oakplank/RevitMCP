using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static bool InvalidFamilyPath(string path)
    {
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return true;
        var invalid = Path.GetInvalidFileNameChars();
        string root = "";
        try { root = Path.GetPathRoot(path) ?? ""; } catch (ArgumentException) { return true; }
        var remainder = root.Length > 0 && path.StartsWith(root, StringComparison.Ordinal)
            ? path[root.Length..] : path;
        foreach (var segment in remainder.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            if (segment.IndexOfAny(invalid) >= 0) return true;
        return false;
    }

    private static IEnumerable<BimOperation> FamilyTools()
    {
        var inspect = new Dictionary<string, object>
        {
            ["family_id"] = Id, ["type_id"] = Id,
            ["include_geometry"] = Flag, ["include_type_parameters"] = Flag,
            ["include_tag_layout"] = Flag
        };
        yield return Op("bim_elements", "inspect_family",
            "Deeply inspects a loaded family or family symbol (family_id or type_id): placement type, hosting requirements, editability, all loaded types with instance counts (including tags) and key type parameters, symbol geometry bounds in feet, MEP connectors, and for tag families usage across views/sheets plus optional include_tag_layout=true inspection of label text styles, wrapping width, 2027 label bindings, and editability blockers.",
            inspect, action: BimAction.Read, check: args =>
            {
                bool family = args.TryGetProperty("family_id", out _);
                bool type = args.TryGetProperty("type_id", out _);
                if (family == type) throw new ArgumentException("Supply exactly one of family_id or type_id.");
            });

        yield return Op("bim_model", "load_family",
            "Loads a .rfa family file (or specific named types via symbol_names) into the project using deterministic non-interactive load options. Preview rolls back cleanly; commit retains the loaded family and types.",
            new()
            {
                ["file_path"] = Str(512), ["symbol_names"] = Many(Str(100), 100),
                ["overwrite_existing"] = Flag, ["overwrite_parameter_values"] = Flag
            }, ["file_path"], BimAction.Preview, args =>
            {
                string path = args.GetProperty("file_path").GetString()!.Trim();
                if (path.Length == 0 || !path.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("file_path must name a .rfa family file.");
                if (InvalidFamilyPath(path))
                    throw new ArgumentException("file_path contains invalid path characters.");
                bool overwriteValues = args.TryGetProperty("overwrite_parameter_values", out var values) && values.GetBoolean();
                bool overwriteExisting = args.TryGetProperty("overwrite_existing", out var existing) && existing.GetBoolean();
                if (overwriteValues && !overwriteExisting)
                    throw new ArgumentException("overwrite_parameter_values=true requires overwrite_existing=true.");
            });

        yield return Op("bim_model", "resolve_family_placement",
            "Analyzes exact placement constraints for a loaded type_id (and optional host_id / level_id) before calling place_family_instances. Reports placement kind, required host category/geometry, sill/offset/reference_direction rules, available planar faces on host_id, and a valid placement template.",
            new()
            {
                ["type_id"] = Id, ["host_id"] = Id, ["level_id"] = Id, ["max_faces"] = Int(1, 50)
            }, ["type_id"]);

        var parameters = Page();
        parameters.Add("name_contains", Str());
        parameters.Add("binding_kind", One("instance", "type", "all"));
        parameters.Add("shared_only", Flag);
        yield return Op("bim_parameters", "list_project_parameters",
            "Lists project and shared parameter bindings (InstanceBinding vs TypeBinding), data types, parameter groups, shared GUIDs, and bound categories in the active document.",
            parameters);

        yield return Op("bim_parameters", "create_project_parameter",
            "Binds a new shared parameter to specified categories as an instance or type parameter. Uses an existing or newly created definition in the project's shared parameter file (or a specified shared_parameters_file path), restoring the application's prior shared parameter file path afterward.",
            new()
            {
                ["name"] = Str(128),
                ["data_type"] = One("text", "integer", "number", "yes_no", "length", "area", "volume", "angle", "currency", "url", "material"),
                ["binding_kind"] = One("instance", "type"),
                ["category_names"] = Many(Str(50), 50),
                ["group"] = One("general", "data", "identity_data", "dimensions", "graphics", "materials", "text", "constraints", "phasing", "other"),
                ["group_name"] = Str(128),
                ["shared_parameters_file"] = Str(512),
                ["user_modifiable"] = Flag,
                ["varies_across_groups"] = Flag
            }, ["name", "data_type", "binding_kind", "category_names"], BimAction.Preview, args =>
            {
                if (string.IsNullOrWhiteSpace(args.GetProperty("name").GetString()))
                    throw new ArgumentException("Supply a nonblank parameter name.");
                if (args.TryGetProperty("group_name", out var groupName) && string.IsNullOrWhiteSpace(groupName.GetString()))
                    throw new ArgumentException("Supply a nonblank group_name.");
                if (args.TryGetProperty("shared_parameters_file", out var sharedFile))
                {
                    string path = sharedFile.GetString()!.Trim();
                    if (path.Length == 0 || InvalidFamilyPath(path))
                        throw new ArgumentException("Supply a valid shared_parameters_file path.");
                }
                foreach (var category in args.GetProperty("category_names").EnumerateArray())
                    if (string.IsNullOrWhiteSpace(category.GetString()))
                        throw new ArgumentException("Supply nonblank category_names.");
            });
    }
}
