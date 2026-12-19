namespace RevitMCP;

internal static partial class BimCatalog
{
    private static IEnumerable<BimOperation> AnnotationTools()
    {
        const string topic = "bim_annotations";
        var types = Page();
        types.Add("kind", One("tag", "text", "linear_dimension", "line_style"));
        types.Add("category_name", Str());
        types.Add("name_contains", Str());
        yield return Op(topic, "list_annotation_types", "List loaded tag and note types, linear dimension types or detail line styles. For tags use a tag category like OST_DoorTags.", types);
        var read = ViewFields(Page());
        read.Add("kind", One("tag", "text", "dimension", "detail_line"));
        yield return Op(topic, "get_view_annotations",
            "Inspect visible tags, text, dimensions and detail lines, including label targets and live dimension values in feet. Use view_id or the current view.", read);

        var audit = ViewFields(Page());
        audit.Add("gap_mm", Num(0, 20));
        audit.Add("max_shift_mm", Num(1, 100));
        yield return Op(topic, "check_annotation_layout",
            "Find possible tag and note overlaps with labels or straight dimension lines. Suggest point_ft for update_annotation on unled ordinary tags. Check the image before committing. Defaults: 1.5 mm gap and 15 mm maximum paper shift.",
            audit);
        static Dictionary<string, object> TagSettings(Dictionary<string, object> fields)
        {
            fields.Add("tag_type_id", Id);
            fields.Add("add_leader", Flag);
            fields.Add("offset_mm", Many(Num(-1000, 1000), 2, 2));
            fields.Add("max_count", Int(1, 500));
            return ViewFields(fields);
        }

        const string tag = " Skips existing tags. offset_mm is [right,up] on paper. Default limit 100 new tags. Use capture=target to inspect the view.";
        yield return Op(topic, "tag_elements_by_id",
            "Tag instances or rooms by IDs, result_handle or selection in the specified view or current view." + tag,
            TagSettings(Targets()), action: BimAction.Preview, check: CheckTargets);
        yield return Op(topic, "tag_all_in_view",
            "Create category tags for untagged instances in a view, for example OST_Doors and OST_Windows." + tag,
            TagSettings(new() { ["category_names"] = Many(Str(), 30) }), ["category_names"], BimAction.Preview);
        yield return Op(topic, "tag_rooms", "Tag room_ids, a result_handle or all_in_view=true." + tag,
            TagSettings(new() { ["room_ids"] = Many(Id, 5000), ["result_handle"] = Str(64), ["all_in_view"] = Flag }),
            action: BimAction.Preview);

        yield return Op(topic, "create_dimension",
            "Create an associative linear dimension. Use stable_references from get_geometry_references and a dimension line in model XYZ feet. expected_length_ft checks the full span and never replaces measured text.",
            ViewFields(new()
            {
                ["line_start_ft"] = Point, ["line_end_ft"] = Point, ["stable_references"] = Many(Str(4096), 100, 2),
                ["dimension_type_id"] = Id, ["expected_length_ft"] = Num(.00001), ["prefix"] = Str(100), ["suffix"] = Str(100)
            }), ["line_start_ft", "line_end_ft", "stable_references"], BimAction.Preview);
        yield return Op(topic, "create_text_note",
            "Create an editable note. point_ft is top insertion in XYZ feet. width_mm is optional wrapping width on paper.",
            ViewFields(new()
            {
                ["point_ft"] = Point, ["text"] = Str(12000), ["text_type_id"] = Id,
                ["alignment"] = One("Left", "Center", "Right"), ["width_mm"] = Num(1, 2000)
            }), ["point_ft", "text"], BimAction.Preview);
        yield return Op(topic, "draw_detail_lines",
            "Draw native detail polylines in a plan, section, elevation, drafting view or sheet. Points use model XYZ feet, projected onto the view. Use closed=true for loops.",
            ViewFields(new() { ["paths"] = Many(Obj(new()
            {
                ["points_ft"] = Many(Point, 501, 2), ["line_style_id"] = Id, ["closed"] = Flag
            }, "points_ft"), 100) }), ["paths"], BimAction.Preview);
        yield return Op(topic, "update_annotation",
            "Update an existing tag or text note in its owner view: move point_ft, edit text (text notes), toggle add_leader, set orientation (Horizontal|Vertical|Model), rotation_degrees (requires Model or omitted orientation), leader_end_condition (Attached|Free on independent tags), or leader_elbow_ft/leader_end_ft (with tagged_element_id for multi-reference tags). Verifies retained state on readback.",
            new()
            {
                ["annotation_id"] = Id, ["point_ft"] = Point, ["text"] = Str(12000), ["add_leader"] = Flag,
                ["orientation"] = One("Horizontal", "Vertical", "Model"),
                ["rotation_degrees"] = Num(-360, 360),
                ["leader_end_condition"] = One("Attached", "Free"),
                ["leader_elbow_ft"] = Point, ["leader_end_ft"] = Point, ["tagged_element_id"] = Id
            },
            ["annotation_id"], BimAction.Preview, CheckUpdateAnnotation);

        var tagEdit = new Dictionary<string, object>
        {
            ["family_id"] = Id, ["type_id"] = Id,
            ["save_as_name"] = Str(120),
            ["overwrite_existing"] = Flag, ["overwrite_parameter_values"] = Flag,
            ["apply_to_tag_ids"] = Many(Id, 500),
            ["target_text_type_ids"] = Many(Id, 50),
            ["text_size_mm"] = Num(0.5, 50),
            ["font"] = Str(120),
            ["width_factor"] = Num(0.1, 10),
            ["wrap_width_mm"] = Num(1, 500),
            ["bold"] = Flag, ["italic"] = Flag, ["opaque_background"] = Flag,
            ["border_scale"] = Num(0.2, 5.0),
            ["family_parameters"] = Many(Obj(new()
            {
                ["name"] = Str(128),
                ["value"] = new { type = new[] { "number", "string", "boolean", "integer" } }
            }, "name", "value"), 50)
        };
        yield return Op(topic, "edit_tag_family",
            "Safely clone (save_as_name, recommended) or overwrite (overwrite_existing=true) a loaded editable tag family to resize label text (text_size_mm, font, width_factor, wrap_width_mm, bold, italic, opaque_background), scale unconstrained border curves (border_scale), or set writable family_parameters (mm for length). Optionally reassign specific tag instances via apply_to_tag_ids in the same rollback-safe preview and single Undo step. Refuses border_scale on constrained, nested, or masked tag layouts. Use inspect_family with include_tag_layout=true first.",
            tagEdit, action: BimAction.Preview, check: CheckEditTagFamily);
    }

    private static void CheckUpdateAnnotation(System.Text.Json.JsonElement args)
    {
        bool any = new[]
        {
            "point_ft", "text", "add_leader", "orientation", "rotation_degrees",
            "leader_end_condition", "leader_elbow_ft", "leader_end_ft"
        }.Any(k => args.TryGetProperty(k, out _));
        if (!any)
            throw new ArgumentException("Provide at least one field to update (point_ft, text, add_leader, orientation, rotation_degrees, leader_end_condition, leader_elbow_ft or leader_end_ft).");
        if (args.TryGetProperty("text", out _) && new[]
            {
                "add_leader", "orientation", "rotation_degrees", "leader_end_condition",
                "leader_elbow_ft", "leader_end_ft", "tagged_element_id"
            }.Any(k => args.TryGetProperty(k, out _)))
            throw new ArgumentException("Cannot combine text note edits with tag-only fields.");
        if (args.TryGetProperty("rotation_degrees", out _) && args.TryGetProperty("orientation", out var orient) &&
            orient.GetString() is "Horizontal" or "Vertical")
            throw new ArgumentException("rotation_degrees requires orientation='Model' (or omit orientation).");
        if (args.TryGetProperty("add_leader", out var leader) && !leader.GetBoolean() &&
            (args.TryGetProperty("leader_elbow_ft", out _) || args.TryGetProperty("leader_end_ft", out _)))
            throw new ArgumentException("Cannot set leader_elbow_ft or leader_end_ft while setting add_leader=false.");
    }

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static void CheckEditTagFamily(System.Text.Json.JsonElement args)
    {
        bool hasFamily = args.TryGetProperty("family_id", out _);
        bool hasType = args.TryGetProperty("type_id", out _);
        if (hasFamily == hasType)
            throw new ArgumentException("Supply exactly one of family_id or type_id.");
        bool hasSaveAs = args.TryGetProperty("save_as_name", out var saveAs);
        bool overwrite = args.TryGetProperty("overwrite_existing", out var ow) && ow.GetBoolean();
        bool overwriteValues = args.TryGetProperty("overwrite_parameter_values", out var ov) && ov.GetBoolean();
        if (hasSaveAs == overwrite)
            throw new ArgumentException("Supply either save_as_name (recommended clone) or overwrite_existing=true, not both.");
        if (overwriteValues && !overwrite)
            throw new ArgumentException("overwrite_parameter_values=true requires overwrite_existing=true.");
        if (overwrite && args.TryGetProperty("apply_to_tag_ids", out _))
            throw new ArgumentException("apply_to_tag_ids is for cloning with save_as_name (overwrite_existing already updates all instances of the family).");
        if (hasSaveAs)
        {
            string name = saveAs.GetString()!.Trim();
            if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.IndexOfAny(['\\', ':', '{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~', '"']) >= 0 ||
                ReservedWindowsNames.Contains(name))
                throw new ArgumentException("save_as_name contains invalid filename or Revit family name characters.");
        }
        bool hasEdit = new[]
        {
            "text_size_mm", "font", "width_factor", "wrap_width_mm",
            "bold", "italic", "opaque_background", "border_scale", "family_parameters"
        }.Any(k => args.TryGetProperty(k, out _));
        if (!hasEdit)
            throw new ArgumentException("Provide at least one tag modification (text_size_mm, font, width_factor, wrap_width_mm, bold, italic, opaque_background, border_scale or family_parameters).");
        if (args.TryGetProperty("font", out var font) && string.IsNullOrWhiteSpace(font.GetString()))
            throw new ArgumentException("Supply a nonblank font name.");
        if (args.TryGetProperty("family_parameters", out var fparams))
            foreach (var item in fparams.EnumerateArray())
                if (string.IsNullOrWhiteSpace(item.GetProperty("name").GetString()))
                    throw new ArgumentException("Supply nonblank family_parameters names.");
    }
}
