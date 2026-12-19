namespace RevitMCP;

internal static partial class BimCatalog
{
    private static Dictionary<string, object> ViewSettings()
    {
        var settings = new Dictionary<string, object>
        {
            ["scale"] = Int(1, 24000), ["detail_level"] = One("Coarse", "Medium", "Fine"),
            ["display_style"] = One("Wireframe", "HLR", "Shading", "ShadingWithEdges", "FlatColors", "Realistic", "RealisticWithEdges"),
            ["template_id"] = Id, ["clear_template"] = Flag, ["hide_annotations"] = Flag,
            ["annotation_crop"] = Flag, ["annotation_offset_mm"] = Num(3.175, 500),
            ["scope_box_id"] = Id, ["clear_scope_box"] = Flag,
            ["crop_min_ft"] = Point, ["crop_max_ft"] = Point, ["crop_active"] = Flag, ["crop_visible"] = Flag,
            ["section_min_ft"] = Point, ["section_max_ft"] = Point, ["clear_section_box"] = Flag,
            ["eye_ft"] = Point, ["look_direction"] = Point, ["name"] = Str()
        };
        return settings;
    }

    private static IEnumerable<BimOperation> ViewTools()
    {
        const string topic = "bim_views";
        yield return Op(topic, "list_view_templates", "Find templates by name or ViewType.", PageWithViewFilters());
        yield return Op(topic, "list_view_types", "List the loaded view family types for creating plans, elevations, sections, callouts and 3D views.", new());
        yield return Op(topic, "get_view_settings", "Read orientation, crop, template, scale, visual style, section box and placement eligibility. Defaults to the current view.", ViewFields());
        yield return Op(topic, "activate_view", "Open and activate the specified existing view immediately. Supply view_id or exact view_name.",
            ViewFields(), action: BimAction.Ui);
        var create = ViewSettings();
        create.Add("kind", One("floor_plan", "ceiling_plan", "structural_plan", "drafting", "3d", "section", "detail", "elevation", "callout"));
        create.Add("view_type_id", Id);
        create.Add("level_id", Id);
        create.Add("parent_view_id", Id);
        create.Add("origin_ft", Point);
        create.Add("width_ft", Num(.01, 100_000));
        create.Add("height_ft", Num(.01, 100_000));
        create.Add("depth_ft", Num(.01, 100_000));
        create.Add("corner_a_ft", Point);
        create.Add("corner_b_ft", Point);
        yield return Op(topic, "create_view",
            "Create a named native view. Plans need level_id. Sections/details use lower-center origin_ft, horizontal look_direction into the model and width_ft, height_ft, depth_ft. Elevations need a parent floor plan, marker origin_ft and horizontal look_direction. Callouts need parent_view_id and two corners. 3D accepts look_direction, eye_ft and section limits. Use capture=target to see the new drawing.",
            create, ["name", "kind"], BimAction.Preview, CheckView);
        var duplicate = ViewFields(ViewSettings());
        duplicate.Add("duplicate_option", One("Duplicate", "WithDetailing", "AsDependent"));
        yield return Op(topic, "duplicate_view", "Duplicate an explicit view and set its name. Default Duplicate. Existing views can be changed with update_view.",
            duplicate, ["name"], BimAction.Preview);
        yield return Op(topic, "create_view_template", "Make a named template from an explicit graphical view.",
            ViewFields(new() { ["name"] = Str() }), ["name"], BimAction.Preview);
        var change = ViewFields(ViewSettings());
        change.Add("view_ids", Many(Id, 50));
        yield return Op(topic, "update_view",
            "Edit an existing view by ID or exact name. For bulk settings use view_ids. crop limits are model-space XYZ bounds projected to the view. HLR means hidden line. Use annotation_crop=true to clip remote markers. annotation_offset_mm is the paper margin around a crop. Use clear_template or clear_scope_box to explicitly detach these controls. Assign a scope_box_id from OST_VolumeOfInterest.",
            change, action: BimAction.Preview);
        var fitCrop = ViewFields(new()
        {
            ["element_ids"] = Many(Id, 5000),
            ["result_handle"] = Str(64),
            ["category_names"] = Many(Str(), 50),
            ["margin_ft"] = Num(0, 500),
            ["clear_scope_box"] = Flag,
            ["crop_visible"] = Flag,
            ["annotation_crop"] = Flag,
            ["annotation_offset_mm"] = Num(3.175, 500),
            ["hide_overflow_annotations"] = Flag,
            ["allow_dependent_or_callout"] = Flag,
            ["target_paper_mm"] = Many(Num(5, 5000), 2, 2),
            ["allowed_scales"] = Many(Int(1, 24000), 50)
        });
        yield return Op(topic, "fit_view_crop",
            "Tightly crop a plan, section, elevation or orthographic 3D view around visible solid host model elements (excluding links, topography, datums, reference planes and annotations), or around explicit element_ids, result_handle or category_names. Guards dependent views and callouts unless allow_dependent_or_callout=true. Enables annotation_crop by default when writable to clip distant markers and datum tails. Always reports overflow_elements extending past the crop. Set hide_overflow_annotations=true to trim overflowing 2D level/grid extents to the crop and hide non-model elements that still protrude outside the crop. Optionally supply target_paper_mm=[width_mm,height_mm] to pick the tightest standard scale (or smallest scale in allowed_scales) that fits that drawing area.",
            fitCrop, action: BimAction.Preview, check: CheckFitCrop);
        var naming = PageWithViewFilters();
        naming.Add("min_group_size", Int(2, 1000));
        yield return Op(topic, "analyze_view_naming_patterns", "Group existing names by view kind, level and number patterns. Report unusual names. Suggestions are advisory.", naming);
        yield return Op(topic, "suggest_view_name_corrections", "Suggest unique names from repeated naming patterns and level assignments. Rechecks current names without changing any view.", naming);
        var photo = ViewFields(Targets());
        photo.Add("capture", One("active", "3d", "both"));
        photo.Add("pixel_size", Int(256, 2048));
        photo.Add("margin_ft", Num(0, 500));
        photo.Add("isolate", Flag);
        photo.Add("hide_annotations", Flag);
        yield return Op("bim_graphics", "export_element_snapshot",
            "Frame up to 500 instances in the specified view or an isometric. Supply element_ids, result_handle or use_active_selection=true. Temporary crop, isolation and visibility changes roll back.",
            photo, check: CheckTargets);
    }

    private static void CheckView(System.Text.Json.JsonElement args)
    {
        var kind = args.GetProperty("kind").GetString();
        void Check(bool needed, params string[] keys)
        {
            foreach (var key in keys)
            {
                bool provided = args.TryGetProperty(key, out _);
                if (needed && !provided) throw new ArgumentException($"{kind} needs {key}.");
                if (!needed && provided) throw new ArgumentException($"{key} does not apply to {kind}.");
            }
        }
        Check(kind is "floor_plan" or "structural_plan" or "ceiling_plan", "level_id");
        Check(kind is "section" or "detail" or "elevation", "origin_ft");
        if (kind != "3d") Check(kind is "section" or "detail" or "elevation", "look_direction");
        Check(kind is "section" or "detail", "width_ft", "height_ft", "depth_ft");
        Check(kind is "elevation" or "callout", "parent_view_id");
        Check(kind == "callout", "corner_a_ft", "corner_b_ft");
        if (kind != "3d") Check(false, "eye_ft", "section_min_ft", "section_max_ft", "clear_section_box");
    }

    private static void CheckFitCrop(System.Text.Json.JsonElement args)
    {
        int selectors = new[] { "element_ids", "result_handle", "category_names" }.Count(k => args.TryGetProperty(k, out _));
        if (selectors > 1)
            throw new ArgumentException("Supply at most one of element_ids, result_handle or category_names.");
        if (args.TryGetProperty("allowed_scales", out _) && !args.TryGetProperty("target_paper_mm", out _))
            throw new ArgumentException("allowed_scales requires target_paper_mm.");
        if (args.TryGetProperty("annotation_offset_mm", out _) &&
            args.TryGetProperty("annotation_crop", out var crop) && !crop.GetBoolean())
            throw new ArgumentException("annotation_offset_mm requires annotation_crop=true.");
    }

    private static Dictionary<string, object> PageWithViewFilters()
    {
        var fields = Page();
        fields.Add("name_contains", Str());
        fields.Add("view_type", Str(64));
        return fields;
    }
}
