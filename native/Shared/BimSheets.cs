namespace RevitMCP;

internal static partial class BimCatalog
{
    private static Dictionary<string, object> PaperSettings() => new()
    {
        ["margins_mm"] = Many(Num(0, 5000), 4, 4), ["gap_mm"] = Num(0, 500)
    };

    private static IEnumerable<BimOperation> SheetTools()
    {
        const string topic = "bim_sheets";
        const string units = " Paper coordinates in mm from the lower left at paper_origin_ft. Check paper_source and content_outside_paper. outside_paper covers a placement and its measured label. Check the PDF for clipping. Default margins follow long border lines in a sheet image. To override use margins_mm=[left,bottom,right,top]. gap_mm defaults to 8.";
        yield return Op(topic, "list_title_blocks", "List loaded title block types and IDs for sheet creation.", Page());
        var layout = PaperSettings();
        layout.Add("sheet_id", Id);
        yield return Op(topic, "get_sheet_layout",
            "Read viewport titles, label_line_length_mm, scales and positions. A null label_mm means no label was measured. Measure schedule segments and title blocks. Check pinned, rotation and saved_position_id before moving. Pass placement_id to capture_revit_view.focus_ids, or use capture=compare with capture_view_id=sheet_id and capture_placement_id for edits. Report placement conflicts." + units,
            layout, ["sheet_id"]);

        var sheet = new Dictionary<string, object>
        {
            ["sheet_number"] = Str(), ["sheet_name"] = Str(), ["titleblock_id"] = Id, ["titleblock_name"] = Str()
        };
        yield return Op(topic, "create_sheet", "Create a native sheet. Use a loaded titleblock_id or exact type name. Omit for an unframed sheet.",
            new(sheet), ["sheet_name", "sheet_number"], BimAction.Preview);
        yield return Op(topic, "update_sheet", "Rename or renumber a sheet, or add one loaded title block to an unframed sheet. Paper starts at the sheet origin. Existing placements stay fixed. Check conflicts and outside_paper.",
            new(sheet) { ["sheet_id"] = Id }, ["sheet_id"], BimAction.Preview);
        var item = ViewFields(new()
        {
            ["center_mm"] = Many(Num(), 2, 2), ["segment_index"] = Int(0, 1000), ["detach_saved_position_id"] = Id
        });
        var place = PaperSettings();
        foreach (var field in sheet.Concat(item)) place.Add(field.Key, field.Value);
        place.Add("target_sheet_id", Id);
        place.Add("target_sheet_name", Str());
        place.Add("arrange", One("preserve", "reflow"));
        item.Add("placement_id", Id);
        place.Add("placements", Many(Obj(item), 30));
        yield return Op(topic, "place_view_on_sheet",
            "Place a view or schedule by view_id or exact view_name on a target_sheet_id or target_sheet_name. To create a new sheet, omit the target and supply titleblock_id or titleblock_name. Supply center_mm for the drawing (excluding its title) or let RevitMCP arrange it in a balanced grid or shelf rows. A Saved Position stays fixed. Omit center_mm to keep it. Only to release this view, pass its exact saved_position_id from get_view_settings or get_sheet_layout as detach_saved_position_id (Revit 2027). For a split schedule set segment_index, starting at 0. For a batch use placements. Each item takes view_id, view_name or an existing placement_id to move. Set arrange=reflow to arrange movable placements (excluding pinned items and Saved Positions) on the target sheet together with any new items (or reflow an existing sheet with no new items). In a workflow, result_id is the sheet ID. Read placements for each placement_id. Checks measured titles, collisions and overflow. Check capture=target." + units,
            place, action: BimAction.Preview);
        var move = PaperSettings();
        move.Add("placement_id", Id);
        move.Add("detach_saved_position_id", Id);
        move.Add("center_mm", Many(Num(), 2, 2));
        move.Add("label_line_length_mm", Num(.1, 5000));
        yield return Op(topic, "move_viewport", "Use placement_id with either center_mm to move a viewport or schedule, or label_line_length_mm alone to resize a viewport title line in place. Line length is measured from the Revit label origin. Check the printed end in the PDF. A Saved Position keeps a viewport fixed. Only to release that assignment when moving, pass its exact saved_position_id from get_sheet_layout as detach_saved_position_id." + units,
            move, ["placement_id"], BimAction.Preview, args =>
            {
                bool resize = args.TryGetProperty("label_line_length_mm", out _);
                if (resize == args.TryGetProperty("center_mm", out _))
                    throw new ArgumentException("Supply exactly one of center_mm and label_line_length_mm.");
                if (resize && args.TryGetProperty("detach_saved_position_id", out _))
                    throw new ArgumentException("Omit detach_saved_position_id when resizing a title line. The Saved Position stays assigned.");
            });
    }
}
