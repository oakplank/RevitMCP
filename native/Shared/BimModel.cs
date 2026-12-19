namespace RevitMCP;

internal static partial class BimCatalog
{
    private static IEnumerable<BimOperation> Modeling()
    {
        const string topic = "bim_model";
        var xy = Many(Num(), 2, 2);
        var loop = Many(xy, 256, 3);
        BimOperation Create(string name, string description, Dictionary<string, object> fields,
            Action<System.Text.Json.JsonElement>? check, params string[] required)
        {
            fields["length_unit"] = One("ft", "in", "mm", "cm", "m");
            return Op(topic, name, description + " Model XY coordinates. length_unit defaults to ft. Readback in feet.",
                fields, required, BimAction.Preview, check);
        }
        BimOperation CreateSimple(string name, string description, Dictionary<string, object> fields, params string[] required) =>
            Create(name, description, fields, null, required);

        yield return CreateSimple("create_level", "Add a named level at a project elevation. Use create_view separately for plans.",
            new() { ["name"] = Str(), ["elevation"] = Num() }, "name", "elevation");
        yield return CreateSimple("create_grids", "Add named straight or curved grids. Use start and end [x,y], plus through for an arc.",
            new() { ["grids"] = Many(Obj(new() { ["name"] = Str(), ["start"] = xy, ["end"] = xy, ["through"] = xy },
                "name", "start", "end"), 128) }, "grids");
        yield return CreateSimple("create_walls", "Add basic walls on centerlines. Each segment has start and end [x,y], optional through for an arc. exterior is left or right looking from start to end. base_offset is relative to level.",
            new()
            {
                ["level_id"] = Id, ["type_id"] = Id, ["height"] = Num(0.001), ["base_offset"] = Num(), ["structural"] = Flag,
                ["segments"] = Many(Obj(new() { ["start"] = xy, ["end"] = xy, ["through"] = xy,
                    ["exterior"] = One("left", "right") }, "start", "end"), 128)
            }, "level_id", "type_id", "height", "segments");
        yield return Create("create_columns",
            "Place loaded architectural (OST_Columns) or structural (OST_StructuralColumns) columns at [x,y] points. Supply either height above base_offset or top_level_id (with optional top_offset). Individual columns may override base_offset, top_offset or height, plus rotation_degrees and mark.",
            new()
            {
                ["level_id"] = Id, ["type_id"] = Id, ["top_level_id"] = Id,
                ["base_offset"] = Num(), ["top_offset"] = Num(), ["height"] = Num(0.001),
                ["columns"] = Many(Obj(new()
                {
                    ["point"] = xy, ["base_offset"] = Num(), ["top_offset"] = Num(),
                    ["height"] = Num(0.001), ["rotation_degrees"] = Num(-360, 360), ["mark"] = Str()
                }, "point"), 200)
            }, CheckColumns, "level_id", "type_id", "columns");
        yield return Create("create_beams",
            "Place loaded structural framing (OST_StructuralFraming) beams, lintels, rafters or braces along straight or curved axes. Supply elevation_offset for horizontal members or per-segment start_offset and end_offset for sloped framing. Set disallow_join=true to prevent automatic end cutbacks.",
            new()
            {
                ["level_id"] = Id, ["type_id"] = Id, ["elevation_offset"] = Num(),
                ["structural_usage"] = One("beam", "brace"),
                ["z_justification"] = One("top", "center", "origin", "bottom"),
                ["y_justification"] = One("left", "center", "origin", "right"),
                ["disallow_join"] = Flag,
                ["segments"] = Many(Obj(new()
                {
                    ["start"] = xy, ["end"] = xy, ["through"] = xy,
                    ["start_offset"] = Num(), ["end_offset"] = Num(), ["mark"] = Str()
                }, "start", "end"), 200)
            }, CheckBeams, "level_id", "type_id", "segments");
#if !REVIT2025
        yield return Op(topic, "set_wall_attachment",
            "Attach basic walls to a specific roof, floor or ceiling at top or base. Use attach=false to detach only this target. Returns verified attachment IDs and measured vertical extents. Revit 2027.",
            new() { ["wall_ids"] = Many(Id, 200), ["target_id"] = Id, ["location"] = One("top", "base"), ["attach"] = Flag },
            ["wall_ids", "target_id", "location", "attach"], BimAction.Preview);
#endif
        yield return CreateSimple("place_family_instances",
            "Place a loaded point family at [x,y] points. For wall-hosted doors and windows use a point on the straight wall axis, host_id, offset from level (sill), optional hand_flipped and facing_flipped. For level families use optional rotation_degrees counterclockwise from the family's initial pose. For WorkPlaneBased families use host_id, offset to the actual planar face, a tangent XYZ reference_direction and optional host_face stable reference. require_clear_host=true requires a negative Revit interference check on this face host. Verify actual axes and openings.",
            new()
            {
                ["level_id"] = Id, ["type_id"] = Id,
                ["placements"] = Many(Obj(new() { ["point"] = xy, ["host_id"] = Id, ["offset"] = Num(),
                    ["hand_flipped"] = Flag, ["facing_flipped"] = Flag, ["rotation_degrees"] = Num(-360, 360),
                    ["host_face"] = Str(2048), ["require_clear_host"] = Flag, ["reference_direction"] = Point, ["mark"] = Str() }, "point"), 100)
            }, "level_id", "type_id", "placements");
        yield return CreateSimple("create_rooms", "Place rooms at interior [x,y] points. Requires closed boundaries. Returns measured finish areas and perimeters.",
            new()
            {
                ["level_id"] = Id,
                ["rooms"] = Many(Obj(new() { ["point"] = xy, ["name"] = Str(), ["number"] = Str() }, "name", "point"), 100)
            }, "level_id", "rooms");
        foreach (var part in new[] { "floor", "ceiling" })
            yield return CreateSimple($"create_{part}",
                $"Create a {part} from an outer [x,y] polygon and optional hole polygons. Omit the repeated closing point. offset is the height above level.",
                new()
                {
                    ["level_id"] = Id, ["type_id"] = Id, ["boundary"] = loop, ["holes"] = Many(loop, 24), ["offset"] = Num()
                }, "level_id", "type_id", "boundary", "offset");
        yield return CreateSimple("create_roof",
            "Create a flat polygon or a rectangular pitched footprint roof. underside is the eave underside height above level. Supply rise/run pitch for pitched roofs. For gable or shed, slope_edge is the 0-based eave index starting at vertex 0.",
            new()
            {
                ["level_id"] = Id, ["type_id"] = Id, ["boundary"] = loop, ["underside"] = Num(),
                ["shape"] = One("flat", "gable", "shed", "hip"), ["pitch"] = Num(0.0001, 12), ["slope_edge"] = Int(0, 3)
            }, "level_id", "type_id", "boundary", "underside", "shape");
    }

    private static void CheckColumns(System.Text.Json.JsonElement args)
    {
        bool hasTopLevel = args.TryGetProperty("top_level_id", out _);
        bool hasTopOffset = args.TryGetProperty("top_offset", out _);
        bool hasHeight = args.TryGetProperty("height", out _);
        if (hasHeight && (hasTopLevel || hasTopOffset))
            throw new ArgumentException("Use either height or top_level_id/top_offset, not both.");
        if (hasTopOffset && !hasTopLevel)
            throw new ArgumentException("top_offset requires top_level_id.");
        foreach (var item in args.GetProperty("columns").EnumerateArray())
        {
            bool itemHeight = item.TryGetProperty("height", out _);
            bool itemTopOffset = item.TryGetProperty("top_offset", out _);
            if (itemHeight && (itemTopOffset || hasTopLevel))
                throw new ArgumentException("A column cannot combine height with top_level_id or top_offset.");
            if (itemTopOffset && !hasTopLevel)
                throw new ArgumentException("Column top_offset requires top_level_id.");
            if (!hasTopLevel && !hasHeight && !itemHeight)
                throw new ArgumentException("Supply top_level_id, height, or a per-column height.");
        }
    }

    private static void CheckBeams(System.Text.Json.JsonElement args)
    {
        double defaultOffset = args.TryGetProperty("elevation_offset", out var def) ? def.GetDouble() : 0;
        foreach (var segment in args.GetProperty("segments").EnumerateArray())
        {
            if (!segment.TryGetProperty("through", out _)) continue;
            double start = segment.TryGetProperty("start_offset", out var s) ? s.GetDouble() : defaultOffset;
            double end = segment.TryGetProperty("end_offset", out var e) ? e.GetDouble() : defaultOffset;
            if (Math.Abs(start - end) > 1e-6)
                throw new ArgumentException("Curved beams (with through) require equal start_offset and end_offset.");
        }
    }
}
