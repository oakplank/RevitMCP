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
        static void LinkFields(Dictionary<string, object> fields)
        {
            fields.Add("link_instance_id", Id);
            fields.Add("linked_element_ids", Many(Id, 500));
        }
        static bool Linked(System.Text.Json.JsonElement args)
        {
            bool link = args.TryGetProperty("link_instance_id", out _);
            bool ids = args.TryGetProperty("linked_element_ids", out _);
            if (link != ids || link && new[] { "element_ids", "target_ids", "result_handle", "use_active_selection" }.Any(k => args.TryGetProperty(k, out _)))
                throw new ArgumentException("For linked tags use link_instance_id and linked_element_ids together, without local targets.");
            return link;
        }
        var read = ViewFields(Page());
        LinkFields(read);
        read.Add("kind", One("tag", "text", "dimension", "detail_line"));
        read.Add("target_ids", Many(Id, 5000));
        read.Add("tag_type_id", Id);
        read.Add("include_hidden", Flag);
        read.Add("result_handle", Str(64));
        yield return Op(topic, "get_view_annotations",
            "Inspect tags (including room, space and area tags), text, dimensions and detail lines in view_id or the current view. Supply target_ids or result_handle for tags and dimensions referencing those local elements. For linked targets use link_instance_id and linked_element_ids. With kind=tag, use tag_type_id for one host type or include_hidden=true to inspect tags outside the visible collection. Values in feet.",
            read, check: args =>
            {
                if ((args.TryGetProperty("include_hidden", out _) || args.TryGetProperty("tag_type_id", out _)) &&
                    (!args.TryGetProperty("kind", out var tagKind) || !tagKind.ValueEquals("tag")))
                    throw new ArgumentException("Use kind=tag with tag_type_id or include_hidden.");
                if (Linked(args) && args.TryGetProperty("kind", out var k) && !k.ValueEquals("tag"))
                    throw new ArgumentException("Use kind=tag to look up tags on linked elements.");
                bool ids = args.TryGetProperty("target_ids", out _), set = args.TryGetProperty("result_handle", out _);
                if (ids && set) throw new ArgumentException("Use target_ids or result_handle.");
                if ((ids || set) && args.TryGetProperty("kind", out var kind) && !kind.ValueEquals("tag") && !kind.ValueEquals("dimension"))
                    throw new ArgumentException("Only tags and dimensions have model targets.");
            });

        var audit = ViewFields(Page());
        audit.Add("annotation_ids", Many(Id, 500));
        audit.Add("gap_mm", Num(0, 20));
        audit.Add("check_linework", Flag);
        audit.Add("max_shift_mm", Num(1, 100));
        yield return Op(topic, "check_annotation_layout",
            "Find overlapping tags, notes and dimensions. Limit checks with annotation_ids. Set check_linework=true for 1-8 independent tags together. For single-reference leaders, check the head and review the estimated path with capture=detail. Deep lines under tag bounds are conflicts. Edge contacts need visual review. Defaults 1.5 mm label gap, 15 mm maximum paper shift. Verify suggested_point_ft together in a preview image, then recheck after commit.",
            audit, check: args =>
            {
                if (args.TryGetProperty("check_linework", out var ink) && ink.GetBoolean() &&
                    (!args.TryGetProperty("annotation_ids", out var ids) || ids.GetArrayLength() is < 1 or > 8))
                    throw new ArgumentException("For check_linework give 1-8 tags in annotation_ids.");
            });
        static Dictionary<string, object> TagSettings(Dictionary<string, object> fields)
        {
            fields.Add("tag_type_id", Id);
            fields.Add("skip_existing", One("any", "same_type"));
            fields.Add("add_leader", Flag);
            fields.Add("offset_mm", Many(Num(-1000, 1000), 2, 2));
            fields.Add("max_count", Int(1, 500));
            return ViewFields(fields);
        }

        static void TagInputs(System.Text.Json.JsonElement args)
        {
            if (args.TryGetProperty("auto_layout", out var layout) && layout.GetBoolean() &&
                args.TryGetProperty("add_leader", out var leader) && leader.GetBoolean())
                throw new ArgumentException("Use auto_layout for independent tags without leaders.");
            if (args.TryGetProperty("skip_existing", out var skip) && skip.ValueEquals("same_type") && !args.TryGetProperty("tag_type_id", out _))
                throw new ArgumentException("Supply a host tag_type_id with skip_existing=same_type.");
        }

        const string tag = " Skips any existing tag, including hidden ones. To add another type, set tag_type_id and skip_existing=same_type. Check existing_tags for skipped tags. offset_mm is [right,up] on paper. Default limit 100 new tags. Use capture=target to inspect the view.";
        const string layout = " In plans, sections and elevations auto_layout=true checks up to 8 new independent tags without leaders in one view. Searches within 24 mm of the target on paper, or 15 mm from offset_mm. Checks drawing clearance. In plans also checks opening alignment, nearby point families and host walls. Inspect linked walls separately. Inspect capture=detail and layout_issue.";
        var targets = TagSettings(Targets());
        targets.Add("auto_layout", Flag);
        LinkFields(targets);
        yield return Op(topic, "tag_elements_by_id",
            "Create tags for instances or rooms by ID, result_handle or selection. For visible linked targets in a plan, section or elevation use link_instance_id with linked_element_ids. Tags and tag_type_id belong to the host." + tag + layout,
            targets, action: BimAction.Preview, check: args => { TagInputs(args); if (!Linked(args)) CheckTargets(args); });
        yield return Op(topic, "tag_all_in_view",
            "Tag all untagged instances in a view by category, for example OST_Doors and OST_Windows." + tag + layout,
            TagSettings(new() { ["category_names"] = Many(Str(), 30), ["auto_layout"] = Flag }), ["category_names"], BimAction.Preview, TagInputs);
        yield return Op(topic, "tag_rooms", "Tag room_ids, a result_handle or all_in_view=true." + tag,
            TagSettings(new() { ["room_ids"] = Many(Id, 5000), ["result_handle"] = Str(64), ["all_in_view"] = Flag }),
            action: BimAction.Preview, check: TagInputs);

        yield return Op(topic, "create_dimension",
            "Create an associative linear dimension in model XYZ feet. Use family_references for unique family planes (e.g. CenterLeftRight for door centers) or stable_references from get_geometry_references. expected_length_ft verifies the measured span.",
            ViewFields(new()
            {
                ["line_start_ft"] = Point, ["line_end_ft"] = Point, ["stable_references"] = Many(Str(4096), 100, 2),
                ["family_references"] = Many(Obj(new() { ["element_id"] = Id, ["kind"] = One(FamilyPlanes) }, "element_id", "kind"), 100, 2),
                ["dimension_type_id"] = Id, ["expected_length_ft"] = Num(.00001), ["prefix"] = Str(100), ["suffix"] = Str(100)
            }), ["line_start_ft", "line_end_ft"], BimAction.Preview, args =>
            {
                if (args.TryGetProperty("stable_references", out _) == args.TryGetProperty("family_references", out _))
                    throw new ArgumentException("Supply either stable_references or family_references.");
            });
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
            "Move or edit an existing tag or text note in its own view. Use point_ft, text (notes), add_leader, orientation (Horizontal|Vertical|Model), rotation_degrees (requires Model or omitted orientation), leader_end_condition (Attached|Free on independent tags), or leader_elbow_ft/leader_end_ft (supply tagged_element_id for multiple references). For any tag edit, tagged_element_id checks the target before and after. To check a link, also pass link_instance_id and use the element ID inside that link.",
            new()
            {
                ["annotation_id"] = Id, ["point_ft"] = Point, ["text"] = Str(12000), ["add_leader"] = Flag,
                ["orientation"] = One("Horizontal", "Vertical", "Model"),
                ["rotation_degrees"] = Num(-360, 360),
                ["leader_end_condition"] = One("Attached", "Free"),
                ["leader_elbow_ft"] = Point, ["leader_end_ft"] = Point, ["tagged_element_id"] = Id, ["link_instance_id"] = Id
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
        if (args.TryGetProperty("link_instance_id", out _) && !args.TryGetProperty("tagged_element_id", out _))
            throw new ArgumentException("Supply tagged_element_id inside the specified link_instance_id.");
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
