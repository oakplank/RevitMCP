using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private const double ModelTolerance = 1 / 304.8;

    private static BimResult CreateModel(Document doc, string op, JsonElement args, CancellationToken token)
    {
        if (doc.IsFamilyDocument) throw new ArgumentException("Open a project to create model elements.");
        double scale = UnitUtils.ConvertToInternalUnits(1, DisplayUnit(Text(args, "length_unit") ?? "ft"));
        if (op == "create_grids") return CreateGrids(doc, args, scale, token);
        if (op == "create_level")
        {
            string name = Nonblank(args, "name");
            var z = Distance(args, "elevation", scale);
            var level = Level.Create(doc, z);
            level.Name = name;
            object Read()
            {
                CheckDistance("Level elevation", level.ProjectElevation, z);
                if (level.Name != name) throw new InvalidOperationException("Level name changed.");
                return new { level_id = level.Id.Value, name = level.Name, elevation_ft = level.ProjectElevation };
            }
            return new(Read, ResultIds: [level.Id]);
        }
        var reference = Required<Level>(doc, args, "level_id");
        return op switch
        {
            "create_walls" => CreateWalls(doc, reference, args, scale, token),
            "create_columns" => CreateColumns(doc, reference, args, scale, token),
            "create_beams" => CreateBeams(doc, reference, args, scale, token),
            "place_family_instances" => PlaceFamilies(doc, reference, args, scale, token),
            "create_rooms" => CreateRooms(doc, reference, args, scale, token),
            "create_floor" or "create_ceiling" => CreateSlab(doc, reference, op, args, scale),
            "create_roof" => NewRoof(doc, reference, args, scale, token),
            _ => throw new ArgumentException("Unsupported creation operation.")
        };
    }

    private static double Distance(JsonElement row, string field, double scale) =>
        row.TryGetProperty(field, out var value) ? value.GetDouble() * scale : 0;

    private static XYZ XYAt(JsonElement pair, double scale, double elevation) =>
        new(pair[0].GetDouble() * scale, pair[1].GetDouble() * scale, elevation);

    private static void CheckDistance(string label, double measured, double expected)
    {
        if (!double.IsFinite(measured) || Math.Abs(measured - expected) > ModelTolerance)
            throw new InvalidOperationException($"{label}: measured {measured:G8} ft, expected {expected:G8} ft within 1 mm.");
    }

    private static void SetLength(Element element, BuiltInParameter key, double length)
    {
        var parameter = element.get_Parameter(key);
        if (parameter == null || Math.Abs(parameter.AsDouble() - length) > 1e-9 &&
            (parameter.IsReadOnly || !parameter.Set(length)))
            throw new ArgumentException($"Cannot set {key} on {element.Id.Value}.");
    }

    private static Curve Axis(JsonElement row, double scale, double z)
    {
        var a = XYAt(row.GetProperty("start"), scale, z);
        var b = XYAt(row.GetProperty("end"), scale, z);
        if (a.DistanceTo(b) < ModelTolerance) throw new ArgumentException("Use distinct start and end points.");
        return row.TryGetProperty("through", out var middle)
            ? Arc.Create(a, b, XYAt(middle, scale, z)) : Line.CreateBound(a, b);
    }

    private static void CheckAxis(Curve actual, Curve expected)
    {
        // Revit can reverse the curve or adjust its Z to a datum extent.
        static double PlanDistance(XYZ p, XYZ q) => new XYZ(p.X - q.X, p.Y - q.Y, 0).GetLength();
        bool reversed = PlanDistance(actual.GetEndPoint(0), expected.GetEndPoint(1)) < ModelTolerance;
        foreach (double s in new[] { 0, 0.5, 1 })
            CheckDistance("Plan axis displacement", PlanDistance(actual.Evaluate(s, true),
                expected.Evaluate(reversed ? 1 - s : s, true)), 0);
    }

    private static BimResult Batch<T>(List<T> elements, Func<T, object> describe, CancellationToken token) where T : Element
    {
        var ids = elements.Select(e => e.Id).ToArray();
        object Read() => new
        {
            count = ids.Length,
            elements = elements.Select(e => { token.ThrowIfCancellationRequested(); return describe(e); }).ToArray()
        };
        return new(Read, ids.Select(i => i.Value).ToArray(), ResultIds: ids);
    }

    private static BimResult CreateGrids(Document doc, JsonElement args, double scale, CancellationToken token)
    {
        var grids = new List<Grid>();
        var input = new Dictionary<ElementId, (Curve Axis, string Name)>();
        foreach (var row in args.GetProperty("grids").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var axis = Axis(row, scale, 0);
            var name = Nonblank(row, "name");
            var grid = axis is Arc arc ? Grid.Create(doc, arc) : Grid.Create(doc, (Line)axis);
            grid.Name = name;
            grids.Add(grid);
            input.Add(grid.Id, (axis, name));
        }
        return Batch(grids, grid =>
        {
            var expected = input[grid.Id];
            CheckAxis(grid.Curve, expected.Axis);
            if (grid.Name != expected.Name) throw new InvalidOperationException("Grid name changed.");
            return new { element_id = grid.Id.Value, name = grid.Name, axis_ft = CurveInfo(grid.Curve) };
        }, token);
    }

    private static BimResult CreateWalls(Document doc, Level level, JsonElement args, double scale, CancellationToken token)
    {
        var type = Required<WallType>(doc, args, "type_id");
        if (type.Kind != WallKind.Basic) throw new ArgumentException("Choose a basic wall type.");
        var height = Distance(args, "height", scale);
        var offset = Distance(args, "base_offset", scale);
        var walls = new List<Wall>();
        var input = new Dictionary<ElementId, (Curve Axis, string? Exterior)>();
        foreach (var segment in args.GetProperty("segments").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var axis = Axis(segment, scale, level.ProjectElevation);
            var wall = Wall.Create(doc, axis, type.Id, level.Id, height, offset, false, Flag(args, "structural"));
            walls.Add(wall);
            input.Add(wall.Id, (axis, Text(segment, "exterior")));
        }
        doc.Regenerate();
        string Side(Wall wall)
        {
            var axis = input[wall.Id].Axis;
            var tangent = axis.ComputeDerivatives(0, true).BasisX.Normalize();
            double dot = XYZ.BasisZ.CrossProduct(tangent).DotProduct(wall.Orientation);
            if (Math.Abs(dot) < 0.99999) throw new InvalidOperationException($"Cannot verify exterior of wall {wall.Id}.");
            return dot > 0 ? "left" : "right";
        }
        foreach (var wall in walls)
            if (input[wall.Id].Exterior is string goal && Side(wall) != goal) wall.Flip();
        return Batch(walls, wall =>
        {
            var expected = input[wall.Id];
            string exterior = Side(wall);
            if (wall.Location is not LocationCurve { Curve: { } axis } || wall.LevelId != level.Id ||
                wall.GetTypeId() != type.Id || (expected.Exterior != null && exterior != expected.Exterior) ||
                wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.AsInteger() != (int)WallLocationLine.WallCenterline)
                throw new InvalidOperationException($"Wall {wall.Id} changed type, placement or orientation.");
            CheckAxis(axis, expected.Axis);
            double bottom = wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET).AsDouble();
            double measured = wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM).AsDouble();
            var attached = wall.get_Parameter(BuiltInParameter.WALL_TOP_IS_ATTACHED)?.AsInteger() == 1;
            if (!attached) CheckDistance("Wall height", measured, height);
            CheckDistance("Wall base offset", bottom, offset);
            return new
            {
                element_id = wall.Id.Value, type_id = type.Id.Value, level_id = level.Id.Value, axis_ft = CurveInfo(axis),
                width_ft = wall.Width, base_offset_ft = bottom, height_ft = attached ? (double?)null : measured, top_attached = attached, exterior
            };
        }, token);
    }

    private static void SetElementIdParam(Element element, BuiltInParameter key, ElementId value)
    {
        var parameter = element.get_Parameter(key);
        if (parameter == null || (parameter.AsElementId() != value && (parameter.IsReadOnly || !parameter.Set(value))))
            throw new ArgumentException($"Cannot set {key} on {element.Id.Value}.");
    }

    private static BimResult CreateColumns(Document doc, Level baseLevel, JsonElement args, double scale, CancellationToken token)
    {
        var type = Required<FamilySymbol>(doc, args, "type_id");
        var category = type.Category?.BuiltInCategory;
        if (category is not (BuiltInCategory.OST_Columns or BuiltInCategory.OST_StructuralColumns))
            throw new ArgumentException("Choose a loaded column type from OST_Columns or OST_StructuralColumns.");
        var placement = type.Family.FamilyPlacementType;
        if (placement != FamilyPlacementType.TwoLevelsBased)
            throw new ArgumentException($"Column family '{type.FamilyName}' has placement type {placement}. create_columns requires a TwoLevelsBased column family (use place_family_instances for fixed-height OneLevelBased families).");
        bool isStructural = category == BuiltInCategory.OST_StructuralColumns;
        var structuralType = isStructural ? StructuralType.Column : StructuralType.NonStructural;
        var topLevel = args.TryGetProperty("top_level_id", out _) ? Required<Level>(doc, args, "top_level_id") : baseLevel;
        double defaultBaseOffset = Distance(args, "base_offset", scale);
        double defaultTopOffset = Distance(args, "top_offset", scale);
        double? defaultHeight = args.TryGetProperty("height", out _) ? Distance(args, "height", scale) : null;

        if (!type.IsActive) type.Activate();
        doc.Regenerate();

        var columns = new List<FamilyInstance>();
        var expected = new Dictionary<ElementId, (XYZ Point, double BaseOffset, Level TopLevel, double TopOffset, double? ExpectedRad, string? Mark)>();
        foreach (var row in args.GetProperty("columns").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            double baseOffset = row.TryGetProperty("base_offset", out _) ? Distance(row, "base_offset", scale) : defaultBaseOffset;
            double? height = row.TryGetProperty("height", out _) ? Distance(row, "height", scale) : defaultHeight;
            double topOffset = height.HasValue
                ? baseOffset + height.Value
                : (row.TryGetProperty("top_offset", out _) ? Distance(row, "top_offset", scale) : defaultTopOffset);
            double baseZ = baseLevel.ProjectElevation + baseOffset;
            double topZ = topLevel.ProjectElevation + topOffset;
            if (topZ <= baseZ + ModelTolerance)
                throw new ArgumentException("Column top elevation must exceed base elevation by more than 1 mm.");

            var site = XYAt(row.GetProperty("point"), scale, baseLevel.ProjectElevation);
            var column = doc.Create.NewFamilyInstance(site, type, baseLevel, structuralType);
            // Avoid transient Top <= Base errors when raising or lowering column extents.
            double currentTopZ = double.NegativeInfinity;
            if (column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM)?.AsElementId() is { } curTopId &&
                doc.GetElement(curTopId) is Level curTop)
            {
                currentTopZ = curTop.ProjectElevation + (column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM)?.AsDouble() ?? 0);
            }
            if (topZ >= currentTopZ)
            {
                SetElementIdParam(column, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, topLevel.Id);
                SetLength(column, BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM, topOffset);
                SetElementIdParam(column, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, baseLevel.Id);
                SetLength(column, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM, baseOffset);
            }
            else
            {
                SetElementIdParam(column, BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, baseLevel.Id);
                SetLength(column, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM, baseOffset);
                SetElementIdParam(column, BuiltInParameter.FAMILY_TOP_LEVEL_PARAM, topLevel.Id);
                SetLength(column, BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM, topOffset);
            }

            double? expectedRad = null;
            if (row.TryGetProperty("rotation_degrees", out var rot))
            {
                double startRad = (column.Location as LocationPoint)?.Rotation ?? 0;
                double deltaRad = rot.GetDouble() * Math.PI / 180;
                if (Math.Abs(deltaRad) > 1e-9)
                    ElementTransformUtils.RotateElement(doc, column.Id, Line.CreateUnbound(site, XYZ.BasisZ), deltaRad);
                expectedRad = startRad + deltaRad;
            }
            string? mark = Text(row, "mark");
            if (mark != null && column.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark) != true)
                throw new ArgumentException("Could not set column mark.");

            columns.Add(column);
            expected.Add(column.Id, (site, baseOffset, topLevel, topOffset, expectedRad, mark));
        }

        doc.Regenerate();
        return Batch(columns, column =>
        {
            var (point, baseOffset, wantTop, topOffset, expectedRad, wantMark) = expected[column.Id];
            if (column.GetTypeId() != type.Id || column.Location is not LocationPoint loc)
                throw new InvalidOperationException($"Column {column.Id.Value} changed type or location kind.");
            CheckDistance($"Column {column.Id.Value} XY", new XYZ(loc.Point.X - point.X, loc.Point.Y - point.Y, 0).GetLength(), 0);
            var curBaseId = column.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM)?.AsElementId();
            var curTopId = column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM)?.AsElementId();
            if (curBaseId != baseLevel.Id || curTopId != wantTop.Id)
                throw new InvalidOperationException($"Column {column.Id.Value} did not retain its base and top levels.");
            double actualBaseOffset = column.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM).AsDouble();
            double actualTopOffset = column.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM).AsDouble();
            CheckDistance($"Column {column.Id.Value} base offset", actualBaseOffset, baseOffset);
            CheckDistance($"Column {column.Id.Value} top offset", actualTopOffset, topOffset);
            double actualHeight = (wantTop.ProjectElevation + actualTopOffset) - (baseLevel.ProjectElevation + actualBaseOffset);
            if (expectedRad.HasValue)
            {
                double diff = Math.Atan2(Math.Sin(loc.Rotation - expectedRad.Value), Math.Cos(loc.Rotation - expectedRad.Value));
                if (Math.Abs(diff) > 1e-3)
                    throw new InvalidOperationException($"Column {column.Id.Value} did not retain its requested rotation.");
            }
            string? actualMark = column.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString();
            if (wantMark != null && actualMark != wantMark)
                throw new InvalidOperationException($"Column {column.Id.Value} did not retain mark '{wantMark}'.");
            using var box = column.get_BoundingBox(null);
            return new
            {
                element_id = column.Id.Value, unique_id = column.UniqueId, type_id = type.Id.Value,
                category = category.ToString(), structural = isStructural,
                base_level_id = curBaseId.Value, top_level_id = curTopId.Value,
                base_offset_ft = actualBaseOffset, top_offset_ft = actualTopOffset,
                height_ft = actualHeight, point_ft = Point(loc.Point),
                rotation_degrees = Math.Round(loc.Rotation * 180.0 / Math.PI, 4), mark = actualMark,
                bounds_ft = box == null ? null : new { min = Point(box.Min), max = Point(box.Max) }
            };
        }, token);
    }

    private static BimResult CreateBeams(Document doc, Level level, JsonElement args, double scale, CancellationToken token)
    {
        var type = Required<FamilySymbol>(doc, args, "type_id");
        if (type.Category?.BuiltInCategory != BuiltInCategory.OST_StructuralFraming)
            throw new ArgumentException("Choose a loaded structural framing type from OST_StructuralFraming.");
        var placement = type.Family.FamilyPlacementType;
        if (placement is not (FamilyPlacementType.CurveDrivenStructural or FamilyPlacementType.CurveBased))
            throw new ArgumentException($"Unsupported framing placement {placement}. Choose a curve-driven structural framing family.");

        var structuralType = Text(args, "structural_usage") == "brace" ? StructuralType.Brace : StructuralType.Beam;
        double defaultOffset = Distance(args, "elevation_offset", scale);
        bool disallowJoin = Flag(args, "disallow_join");
        int? zJust = Text(args, "z_justification") switch
        {
            "top" => (int)ZJustification.Top, "center" => (int)ZJustification.Center,
            "origin" => (int)ZJustification.Origin, "bottom" => (int)ZJustification.Bottom, _ => null
        };
        int? yJust = Text(args, "y_justification") switch
        {
            "left" => (int)YJustification.Left, "center" => (int)YJustification.Center,
            "origin" => (int)YJustification.Origin, "right" => (int)YJustification.Right, _ => null
        };

        if (!type.IsActive) type.Activate();
        doc.Regenerate();

        var beams = new List<FamilyInstance>();
        var expected = new Dictionary<ElementId, (Curve Axis, double StartOffset, double EndOffset, string? Mark)>();
        foreach (var segment in args.GetProperty("segments").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            double startOffset = segment.TryGetProperty("start_offset", out _) ? Distance(segment, "start_offset", scale) : defaultOffset;
            double endOffset = segment.TryGetProperty("end_offset", out _) ? Distance(segment, "end_offset", scale) : defaultOffset;
            double z0 = level.ProjectElevation + startOffset;
            double z1 = level.ProjectElevation + endOffset;
            var p0 = XYAt(segment.GetProperty("start"), scale, z0);
            var p1 = XYAt(segment.GetProperty("end"), scale, z1);
            if (p0.DistanceTo(p1) < ModelTolerance)
                throw new ArgumentException("Use distinct start and end points.");
            Curve axis;
            if (segment.TryGetProperty("through", out var middle))
            {
                if (Math.Abs(startOffset - endOffset) > ModelTolerance)
                    throw new ArgumentException("Curved beams require equal start_offset and end_offset.");
                axis = Arc.Create(p0, p1, XYAt(middle, scale, z0));
            }
            else axis = Line.CreateBound(p0, p1);

            var beam = doc.Create.NewFamilyInstance(axis, type, level, structuralType);
            if (disallowJoin)
            {
                StructuralFramingUtils.DisallowJoinAtEnd(beam, 0);
                StructuralFramingUtils.DisallowJoinAtEnd(beam, 1);
            }
            if (zJust.HasValue)
            {
                var p = beam.get_Parameter(BuiltInParameter.Z_JUSTIFICATION);
                if (p == null || (p.AsInteger() != zJust.Value && (p.IsReadOnly || !p.Set(zJust.Value))))
                    throw new ArgumentException($"Cannot set z_justification on framing element {beam.Id.Value}.");
            }
            if (yJust.HasValue)
            {
                var p = beam.get_Parameter(BuiltInParameter.Y_JUSTIFICATION);
                if (p == null || (p.AsInteger() != yJust.Value && (p.IsReadOnly || !p.Set(yJust.Value))))
                    throw new ArgumentException($"Cannot set y_justification on framing element {beam.Id.Value}.");
            }
            string? mark = Text(segment, "mark");
            if (mark != null && beam.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark) != true)
                throw new ArgumentException("Could not set beam mark.");

            beams.Add(beam);
            expected.Add(beam.Id, (axis, startOffset, endOffset, mark));
        }

        doc.Regenerate();
        return Batch(beams, beam =>
        {
            var (axis, startOffset, endOffset, wantMark) = expected[beam.Id];
            if (beam.GetTypeId() != type.Id || beam.Location is not LocationCurve { Curve: { } actual })
                throw new InvalidOperationException($"Beam {beam.Id.Value} changed type or location kind.");
            bool reversed = actual.GetEndPoint(0).DistanceTo(axis.GetEndPoint(1)) < ModelTolerance &&
                actual.GetEndPoint(1).DistanceTo(axis.GetEndPoint(0)) < ModelTolerance;
            foreach (double s in new[] { 0.0, 0.5, 1.0 })
                CheckDistance($"Beam {beam.Id.Value} 3D axis",
                    actual.Evaluate(s, true).DistanceTo(axis.Evaluate(reversed ? 1 - s : s, true)), 0);
            if (beam.StructuralType != structuralType)
                throw new InvalidOperationException($"Beam {beam.Id.Value} has structural usage {beam.StructuralType}, expected {structuralType}.");
            var refLevelId = beam.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM)?.AsElementId();
            long actualRefLevelId = refLevelId != null && refLevelId != ElementId.InvalidElementId ? refLevelId.Value : level.Id.Value;
            bool joinStart = StructuralFramingUtils.IsJoinAllowedAtEnd(beam, 0);
            bool joinEnd = StructuralFramingUtils.IsJoinAllowedAtEnd(beam, 1);
            if (disallowJoin && (joinStart || joinEnd))
                throw new InvalidOperationException($"Beam {beam.Id.Value} did not retain disallow_join at both ends.");
            if (zJust.HasValue && beam.get_Parameter(BuiltInParameter.Z_JUSTIFICATION)?.AsInteger() != zJust.Value)
                throw new InvalidOperationException($"Beam {beam.Id.Value} did not retain z_justification.");
            if (yJust.HasValue && beam.get_Parameter(BuiltInParameter.Y_JUSTIFICATION)?.AsInteger() != yJust.Value)
                throw new InvalidOperationException($"Beam {beam.Id.Value} did not retain y_justification.");
            string? actualMark = beam.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString();
            if (wantMark != null && actualMark != wantMark)
                throw new InvalidOperationException($"Beam {beam.Id.Value} did not retain mark '{wantMark}'.");
            var actualStart = actual.GetEndPoint(reversed ? 1 : 0);
            var actualEnd = actual.GetEndPoint(reversed ? 0 : 1);
            double measuredStartOffset = actualStart.Z - level.ProjectElevation;
            double measuredEndOffset = actualEnd.Z - level.ProjectElevation;
            using var box = beam.get_BoundingBox(null);
            return new
            {
                element_id = beam.Id.Value, unique_id = beam.UniqueId, type_id = type.Id.Value,
                level_id = actualRefLevelId, requested_level_id = level.Id.Value,
                structural_usage = beam.StructuralType.ToString(),
                axis_ft = CurveInfo(actual), length_ft = actual.Length,
                start_offset_ft = measuredStartOffset, end_offset_ft = measuredEndOffset,
                disallow_join = !joinStart && !joinEnd, join_allowed_start = joinStart, join_allowed_end = joinEnd,
                mark = actualMark,
                bounds_ft = box == null ? null : new { min = Point(box.Min), max = Point(box.Max) }
            };
        }, token);
    }

#if !REVIT2025
    private static BimResult AttachWalls(Document doc, JsonElement args, CancellationToken token)
    {
        var target = Required<Element>(doc, args, "target_id");
        var location = Text(args, "location") == "base" ? AttachmentLocation.Base : AttachmentLocation.Top;
        var attach = Flag(args, "attach");
        if (target is not (RoofBase or Floor or Ceiling) || !Wall.IsValidTargetAttachment(doc, target.Id))
            throw new ArgumentException("Choose a valid roof, floor or ceiling attachment target.");
        var walls = new List<Wall>();
        foreach (var id in args.GetProperty("wall_ids").EnumerateArray().Select(ParseId).Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (doc.GetElement(new ElementId(id)) is not Wall { WallType.Kind: WallKind.Basic } wall)
                throw new ArgumentException($"Expected a basic wall at {id}.");
            CheckEditable(wall);
            bool linked = wall.GetAttachmentIds(location).Contains(target.Id);
            if (attach && !linked) wall.AddAttachment(target.Id, location);
            if (!attach && linked) wall.RemoveAttachment(target.Id, location);
            walls.Add(wall);
        }
        return Batch(walls, wall =>
        {
            var ids = wall.GetAttachmentIds(location).Select(id => id.Value).Order().ToArray();
            if (ids.Contains(target.Id.Value) != attach)
                throw new InvalidOperationException($"Revit did not retain the attachment change for wall {wall.Id}.");
            using var box = wall.get_BoundingBox(null);
            return new { element_id = wall.Id.Value, attached_ids = ids,
                bounds_ft = box == null ? null : new { min = Point(box.Min), max = Point(box.Max) } };
        }, token);
    }
#endif

    private static BimResult CreateRooms(Document doc, Level level, JsonElement args, double scale, CancellationToken token)
    {
        var rooms = new List<Room>();
        var input = new Dictionary<ElementId, (XYZ Point, string Name, string? Number)>();
        foreach (var row in args.GetProperty("rooms").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var point = XYAt(row.GetProperty("point"), scale, level.ProjectElevation);
            var room = doc.Create.NewRoom(level, new UV(point.X, point.Y)) ?? throw new InvalidOperationException("Room placement failed.");
            string name = Nonblank(row, "name");
            string? number = Text(row, "number");
            room.Name = name;
            if (number != null) room.Number = number;
            rooms.Add(room);
            input.Add(room.Id, (point, name, number));
        }
        return Batch(rooms, room =>
        {
            var expected = input[room.Id];
            string name = room.get_Parameter(BuiltInParameter.ROOM_NAME).AsString();
            if (room.LevelId != level.Id || room.Location is not LocationPoint site || name != expected.Name ||
                expected.Number != null && room.Number != expected.Number || room.Area <= 0 || room.Perimeter <= 0)
                throw new InvalidOperationException($"Check enclosure and identity of room '{expected.Name}'.");
            CheckDistance("Room seed", site.Point.DistanceTo(expected.Point), 0);
            return new { element_id = room.Id.Value, name, number = room.Number, point_ft = Point(site.Point),
                level_id = room.LevelId.Value, area_sq_ft = room.Area, perimeter_ft = room.Perimeter };
        }, token);
    }

    private static BimResult CreateSlab(Document doc, Level level, string op, JsonElement args, double scale)
    {
        var type = Required<HostObjAttributes>(doc, args, "type_id");
        bool floor = op == "create_floor";
        if (floor ? type is not FloorType { IsFoundationSlab: false } : type is not CeilingType)
            throw new ArgumentException($"Choose a loaded architectural {(floor ? "floor" : "ceiling")} type.");
        double offset = Distance(args, "offset", scale);
        double Area(IList<XYZ> p) => Math.Abs(Enumerable.Range(0, p.Count)
            .Sum(i => p[i].CrossProduct(p[(i + 1) % p.Count]).Z)) / 2;
        var loops = new List<CurveLoop>();
        double Add(JsonElement polygon)
        {
            var p = polygon.EnumerateArray().Select(v => XYAt(v, scale, level.ProjectElevation)).ToArray();
            var loop = new CurveLoop();
            for (int i = 0; i < p.Length; i++) loop.Append(Line.CreateBound(p[i], p[(i + 1) % p.Length]));
            loops.Add(loop);
            return Area(p);
        }
        double area = Add(args.GetProperty("boundary"));
        if (args.TryGetProperty("holes", out var holes))
            foreach (var hole in holes.EnumerateArray()) area -= Add(hole);
        if (area <= 0 || !BoundaryValidation.IsValidHorizontalBoundary(loops))
            throw new ArgumentException("The boundary needs positive area and non-intersecting loops.");
        HostObject slab = floor ? Floor.Create(doc, loops, type.Id, level.Id) : Ceiling.Create(doc, loops, type.Id, level.Id);
        var key = floor ? BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM : BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM;
        SetLength(slab, key, offset);
        object Read()
        {
            if (slab.GetTypeId() != type.Id || slab.LevelId != level.Id) throw new InvalidOperationException("Type or level changed.");
            double measured = slab.get_Parameter(key).AsDouble();
            CheckDistance("Slab offset", measured, offset);
            double actual = 0;
            foreach (var r in floor ? HostObjectUtils.GetTopFaces(slab) : HostObjectUtils.GetBottomFaces(slab))
            {
                if (slab.GetGeometryObjectFromReference(r) is not PlanarFace face || Math.Abs(face.FaceNormal.Z) < 0.99999)
                    throw new InvalidOperationException("Expected a horizontal slab face.");
                CheckDistance("Finish elevation", face.Origin.Z, level.ProjectElevation + offset);
                actual += face.Area;
            }
            if (Math.Abs(area - actual) > ModelTolerance * ModelTolerance)
                throw new InvalidOperationException($"Expected {area:G8} sq ft, measured {actual:G8} sq ft. Check holes and cuts.");
            return new { element_id = slab.Id.Value, type_id = type.Id.Value, level_id = level.Id.Value,
                area_sq_ft = actual, offset_ft = measured, elevation_ft = level.ProjectElevation + measured, holes = loops.Count - 1 };
        }
        return new(Read, [slab.Id.Value], ResultIds: [slab.Id]);
    }

    private static BimResult NewRoof(Document doc, Level level, JsonElement args, double scale, CancellationToken token)
    {
        var type = Required<RoofType>(doc, args, "type_id");
        using var structure = type.GetCompoundStructure() ?? throw new ArgumentException("Choose a compound roof type.");
        var points = args.GetProperty("boundary").EnumerateArray()
            .Select(p => new PlanPoint(p[0].GetDouble() * scale, p[1].GetDouble() * scale)).ToArray();
        string shape = Nonblank(args, "shape");
        if (args.TryGetProperty("pitch", out _) != (shape != "flat") ||
            args.TryGetProperty("slope_edge", out _) != (shape is "gable" or "shed"))
            throw new ArgumentException("Use pitch for pitched roofs only. Use slope_edge for gable or shed only.");
        var roof = new PlanRoof("roof", type.Id.Value, points, Distance(args, "underside", scale), structure.GetWidth(),
            Shape: shape, Pitch: Distance(args, "pitch", 1), SlopeEdge: Number(args, "slope_edge", 0));
        return HousePlacement.PlaceRoof(doc, level, roof, token);
    }
}

internal sealed partial class HousePlacement
{
    // Share the exact pitch, edge matching, eave adjustment and face checks
    // with the multi-story builder, including Revit's edge reordering.
    internal static BimResult PlaceRoof(Document doc, Level level, PlanRoof roof, CancellationToken token)
    {
        var plan = new HousePlan(level.Id.Value, [], [], [], [], [], [], [roof]);
        PlanGeometry.Check(plan, []);
        var placement = new HousePlacement(doc, plan, token, new HouseResources());
        var item = placement.CreateRoof(roof);
        placement.ids[roof.Id] = item.Id.Value;
        doc.Regenerate();
        placement.AlignHosts();
        return new(() => new { element_id = item.Id.Value, level_id = level.Id.Value, measurements = placement.MeasureRoof(roof) },
            [item.Id.Value], ResultIds: [item.Id]);
    }
}
