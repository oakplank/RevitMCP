using System.Text.Json;

namespace RevitMCP;

internal static partial class BimCatalog
{
    private static void CheckPlainFileName(string value, string field)
    {
        if (value.Contains('\\') || value.Contains('/') || value.Contains(".."))
            throw new ArgumentException($"{field} must be a plain file name without path separators or '..'.");
    }

    private static void CheckNonblankField(JsonElement args, string field)
    {
        if (args.TryGetProperty(field, out var value) && string.IsNullOrWhiteSpace(value.GetString()))
            throw new ArgumentException($"{field} must be nonblank.");
    }

    private static IEnumerable<BimOperation> DocumentationTools()
    {
        const string sheets = "bim_sheets";
        var revisions = Page();
        revisions.Add("sheet_id", Id);
        revisions.Add("sheet_number", Str());
        yield return Op(sheets, "list_revisions",
            "List project revisions and sheet counts, or pass sheet_id or an exact sheet_number for the scheduled revisions on that sheet, including numbers, explicit inclusions and cloud counts. With PerSheet numbering, project-wide rows have no single revision_number. Check title_block_revision_schedule_count and confirm printed rows in the PDF. Visibility applies to clouds and tags. Counts include unprinted clouds and sheets without a revision table.",
            revisions, check: args =>
            {
                CheckNonblankField(args, "sheet_number");
                if (args.TryGetProperty("sheet_id", out _) && args.TryGetProperty("sheet_number", out _))
                    throw new ArgumentException("Use sheet_id or sheet_number, not both.");
            });

        yield return Op(sheets, "create_revision",
            "Create a new unissued project revision. description is required. visibility chooses Hidden, CloudAndTagVisible or TagVisible.",
            new()
            {
                ["date"] = Str(64), ["description"] = Str(256), ["issued_to"] = Str(128),
                ["issued_by"] = Str(128), ["visibility"] = One("Hidden", "CloudAndTagVisible", "TagVisible")
            }, ["description"], BimAction.Preview, args => CheckNonblankField(args, "description"));

        yield return Op(sheets, "set_sheet_revisions",
            "Include or exclude project revisions in the Revisions On Sheet schedule of one or more sheets. mode=add appends, remove detaches explicit inclusion, replace sets the exact additional revision list. In replace mode [] clears explicit additions. Check scheduled_revision_ids. Clouds can keep revisions on a sheet after removal.",
            new()
            {
                ["sheet_ids"] = Many(Id, 200), ["revision_ids"] = Many(Id, 100, 0),
                ["mode"] = One("add", "remove", "replace")
            }, ["sheet_ids", "revision_ids", "mode"], BimAction.Preview);

        yield return Op(sheets, "remove_view_from_sheet",
            "Remove viewport or schedule placements from their sheets without deleting the underlying views or schedules. Use placement IDs from get_sheet_layout or list_sheets.",
            new() { ["placement_ids"] = Many(Id, 50) }, ["placement_ids"], BimAction.Preview);

        var align = PaperSettings();
        align.Add("mode", One("align_on_sheet", "match_across_sheets"));
        align.Add("anchor_placement_id", Id);
        align.Add("placement_ids", Many(Id, 50));
        align.Add("axis", One("left", "right", "top", "bottom", "center_x", "center_y"));
        yield return Op(sheets, "align_viewports",
            "Align viewports or schedules on one sheet along an edge or center axis, or copy the anchor's exact sheet center onto target placements on other sheets. Two steps can align different axes to different anchors. Final alignments, margins, gaps and overlaps are verified. Paper coordinates in mm from the sheet's lower left. Default margins follow long border lines in a sheet image. To override use margins_mm=[left,bottom,right,top]. gap_mm defaults to 8.",
            align, ["mode", "anchor_placement_id", "placement_ids"], BimAction.Preview, args =>
            {
                bool onSheet = args.GetProperty("mode").ValueEquals("align_on_sheet");
                bool hasAxis = args.TryGetProperty("axis", out _);
                if (onSheet && !hasAxis) throw new ArgumentException("align_on_sheet requires axis.");
                if (!onSheet && hasAxis) throw new ArgumentException("match_across_sheets must omit axis.");
            });

        yield return Op(sheets, "export_views_pdf",
            "Export views and sheets to PDF with native PDF options. Requires an absolute output_directory. combine=true merges into file_name (default derived from the project title); combine=false exports separate files with Revit naming. Use a new name or a fresh folder. Set allow_overwrite only for intentional replacement. Returns paths and sizes.",
            new()
            {
                ["view_ids"] = Many(Id, 200), ["output_directory"] = Str(512), ["file_name"] = Str(200),
                ["combine"] = Flag, ["allow_overwrite"] = Flag, ["color_depth"] = One("Color", "GrayScale", "BlackLine"),
                ["raster_quality"] = One("Low", "Medium", "High", "Presentation"),
                ["hide_crop_boundaries"] = Flag, ["hide_scope_boxes"] = Flag,
                ["hide_reference_plane"] = Flag, ["stop_on_error"] = Flag
            }, ["view_ids", "output_directory"], BimAction.Ui, args =>
            {
                if (string.IsNullOrWhiteSpace(args.GetProperty("output_directory").GetString()))
                    throw new ArgumentException("output_directory must be nonblank.");
                if (args.TryGetProperty("file_name", out var name))
                {
                    string value = name.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("file_name must be nonblank when supplied.");
                    CheckPlainFileName(value, "file_name");
                }
            });

        yield return Op(sheets, "export_views_dwg",
            "Export views and sheets to DWG with native DWG options. Requires an absolute output_directory. setup_name selects a project DWG export setup when present; file_name_prefix is optional. Use a fresh folder. Set allow_overwrite only for intentional replacement. Check companion_files for plot settings and images.",
            new()
            {
                ["view_ids"] = Many(Id, 200), ["output_directory"] = Str(512),
                ["file_name_prefix"] = Str(120), ["allow_overwrite"] = Flag, ["setup_name"] = Str(128), ["merged_views"] = Flag
            }, ["view_ids", "output_directory"], BimAction.Ui, args =>
            {
                if (string.IsNullOrWhiteSpace(args.GetProperty("output_directory").GetString()))
                    throw new ArgumentException("output_directory must be nonblank.");
                if (args.TryGetProperty("file_name_prefix", out var prefix) && prefix.GetString() is { } value)
                    CheckPlainFileName(value, "file_name_prefix");
                if (args.TryGetProperty("setup_name", out var setup) && string.IsNullOrWhiteSpace(setup.GetString()))
                    throw new ArgumentException("setup_name must be nonblank when supplied.");
            });

        const string annotations = "bim_annotations";
        var detail = Page();
        detail.Add("kind", One("filled_region", "spot_dimension", "detail_component", "all"));
        detail.Add("name_contains", Str());
        yield return Op(annotations, "list_detail_types",
            "List loaded FilledRegionType hatch and masking region types, SpotDimensionType elevation and coordinate types, and loaded OST_DetailComponents family symbols. Filter by kind or name.",
            detail);

        yield return Op(annotations, "create_revision_cloud",
            "Create a native RevisionCloud in a graphical view or sheet from a closed polygon of model XYZ feet projected onto the view. Supply at least 3 points and an unissued revision. The polygon closes automatically. On sheets, check paper_origin_ft in get_sheet_layout. A cloud past a verified paper edge blocks commit unless allow_off_sheet=true. It may affect the schedule without printing.",
            ViewFields(new()
            {
                ["revision_id"] = Id, ["points_ft"] = Many(Point, 200, 3), ["allow_off_sheet"] = Flag,
                ["comments"] = Str(500), ["mark"] = Str(100)
            }), ["revision_id", "points_ft"], BimAction.Preview);

        yield return Op(annotations, "create_filled_region",
            "Create a view-specific native FilledRegion hatch or masking region from an outer polygon boundary_ft and optional holes_ft loops. Points are XYZ feet projected onto the view plane.",
            ViewFields(new()
            {
                ["filled_region_type_id"] = Id, ["boundary_ft"] = Many(Point, 256, 3),
                ["holes_ft"] = Many(Many(Point, 256, 3), 24)
            }), ["filled_region_type_id", "boundary_ft"], BimAction.Preview);

        yield return Op(annotations, "place_detail_components",
            "Place loaded OST_DetailComponents family symbol instances in a 2D graphical view or drafting view at point_ft with optional rotation_degrees counterclockwise.",
            ViewFields(new()
            {
                ["type_id"] = Id,
                ["placements"] = Many(Obj(new()
                {
                    ["point_ft"] = Point, ["rotation_degrees"] = Num(-360, 360)
                }, "point_ft"), 100)
            }), ["type_id", "placements"], BimAction.Preview);

        yield return Op(annotations, "create_spot_dimension",
            "Create a native spot elevation or spot coordinate bound to a model reference from get_geometry_references. origin_ft is on the reference; bend_ft and end_ft follow the view plane. type_id optionally selects a matching SpotDimensionType.",
            ViewFields(new()
            {
                ["kind"] = One("elevation", "coordinate"), ["stable_reference"] = Str(4096),
                ["origin_ft"] = Point, ["bend_ft"] = Point, ["end_ft"] = Point,
                ["has_leader"] = Flag, ["has_shoulder"] = Flag, ["type_id"] = Id
            }), ["kind", "stable_reference", "origin_ft", "bend_ft", "end_ft"], BimAction.Preview, args =>
            {
                if (args.TryGetProperty("has_shoulder", out var shoulder) && shoulder.GetBoolean() &&
                    (!args.TryGetProperty("has_leader", out var leader) || !leader.GetBoolean()))
                    throw new ArgumentException("has_shoulder requires has_leader=true.");
            });
    }
}
