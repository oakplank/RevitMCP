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
        const string units = " Paper coordinates in mm from the sheet's lower left. Default margins follow long border lines in a sheet image. To override use margins_mm=[left,bottom,right,top]. gap_mm defaults to 8.";
        yield return Op(topic, "list_title_blocks", "List loaded title block types and IDs for sheet creation.", Page());
        var layout = PaperSettings();
        layout.Add("sheet_id", Id);
        yield return Op(topic, "get_sheet_layout",
            "Measure viewports, titles, schedule segments and title blocks. Pass placement_id to capture_revit_view.focus_ids, or use capture=compare with capture_view_id=sheet_id and capture_placement_id for edits. Report placement conflicts." + units,
            layout, ["sheet_id"]);

        var sheet = new Dictionary<string, object>
        {
            ["sheet_number"] = Str(), ["sheet_name"] = Str(), ["titleblock_id"] = Id, ["titleblock_name"] = Str()
        };
        yield return Op(topic, "create_sheet", "Create a native sheet. Use a loaded titleblock_id or exact type name. Omit for an unframed sheet.",
            new(sheet), ["sheet_name", "sheet_number"], BimAction.Preview);
        yield return Op(topic, "update_sheet", "Set the sheet number or name of one existing sheet.",
            new() { ["sheet_id"] = Id, ["sheet_number"] = Str(), ["sheet_name"] = Str() }, ["sheet_id"], BimAction.Preview);
        var item = ViewFields(new()
        {
            ["center_mm"] = Many(Num(), 2, 2), ["segment_index"] = Int(0, 1000)
        });
        var place = PaperSettings();
        foreach (var field in sheet.Concat(item)) place.Add(field.Key, field.Value);
        place.Add("target_sheet_id", Id);
        place.Add("target_sheet_name", Str());
        place.Add("arrange", One("preserve", "reflow"));
        item.Add("placement_id", Id);
        place.Add("placements", Many(Obj(item), 30));
        yield return Op(topic, "place_view_on_sheet",
            "Place a view or schedule by view_id or exact view_name on a target_sheet_id or target_sheet_name. To create a new sheet, omit the target and supply titleblock_id or titleblock_name. Supply center_mm for the drawing (excluding its title) or let RevitMCP arrange it in a balanced grid or shelf rows. For a batch use placements instead. Each item takes view_id, view_name or an existing placement_id to move. Set arrange=reflow to re-balance all unpinned placements on the target sheet together with any new items (or reflow an existing sheet with no new items). Honours measured titles. Fails on collision or overflow. Check capture=target." + units,
            place, action: BimAction.Preview);
        var move = PaperSettings();
        move.Add("placement_id", Id);
        move.Add("center_mm", Many(Num(), 2, 2));
        yield return Op(topic, "move_viewport", "Move an existing viewport or schedule by placement_id. Supply the new drawing center_mm, excluding its title." + units,
            move, ["placement_id", "center_mm"], BimAction.Preview);
    }
}
