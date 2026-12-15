using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static class HouseBuilder
{
    // The caller owns the transaction and the outer rollback group. Measurements
    // run after the inner commit, when Revit has finished joining the walls.
    internal static Func<object> Prepare(UIApplication app, HousePlan plan, CancellationToken cancellation, ScriptEdits edits)
    {
        var ui = app.ActiveUIDocument ?? throw new InvalidOperationException("Open a project first.");
        var doc = ui.Document;
        var active = WorkingView.Require(ui);
        var shared = new HouseResources();
        var jobs = new List<HousePlacement>();
        if (plan.Stories.Length == 0)
            jobs.Add(new HousePlacement(doc, plan, cancellation, shared));
        else
        {
            using var collector = new FilteredElementCollector(doc);
            var levels = collector.OfClass(typeof(Level)).Cast<Level>().ToArray();
            foreach (var s in plan.Stories)
            {
                cancellation.ThrowIfCancellationRequested();
                var found = levels.Where(l => Math.Abs(l.ProjectElevation - s.Elevation) <= 1 / 304.8 &&
                    (s.LevelId == 0 || l.Id.Value == s.LevelId)).ToArray();
                if (found.Length > 1 || s.LevelId > 0 && found.Length != 1)
                    throw new InvalidOperationException($"Story {s.Id}. Choose a unique level_id at {s.Elevation:G8} ft.");
                var level = found.SingleOrDefault() ?? Level.Create(doc, s.Elevation);
                if (found.Length == 0) level.Name = s.Id;
                using var views = new FilteredElementCollector(doc);
                var view = views.OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel?.Id == level.Id);
                if (view == null)
                {
                    using var types = new FilteredElementCollector(doc);
                    var type = types.OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>()
                        .FirstOrDefault(t => t.ViewFamily == ViewFamily.FloorPlan)
                        ?? throw new InvalidOperationException("This document has no floor plan view type.");
                    view = ViewPlan.Create(doc, type.Id, level.Id);
                }
                jobs.Add(new HousePlacement(doc, plan.On(s) with { LevelId = level.Id.Value },
                    cancellation, shared, s, found.Length == 0, view.Id.Value));
            }
            doc.Regenerate();
        }
        foreach (var job in jobs) job.Place(active);
        if (plan.Stairs.Length > 0)
        {
            var byStory = jobs.ToDictionary(job => job.Story!.Id);
            edits.AfterCommit = () =>
            {
                foreach (var stair in plan.Stairs)
                    byStory[stair.Story].Connect(stair, byStory[stair.TopStory], edits);
            };
        }

        return () =>
        {
            var elements = new List<object>();
            foreach (var job in jobs) job.Measure(elements);
            return new
            {
                level_id = jobs[0].LevelId, level_elevation_ft = jobs[0].Elevation,
                tolerance_mm = 1, angle_tolerance_degrees = 0.25,
                stories = jobs.Where(j => j.Story != null).Select(j => j.MeasureStory()).ToArray(),
                elements, created_types = shared.CreatedTypes, assemblies = shared.Assemblies.Values.ToArray(),
                warnings = shared.Warnings.ToArray()
            };
        };
    }
}

internal sealed partial class HousePlacement
{
    private readonly Document doc;
    private HousePlan plan;
    private readonly CancellationToken cancellation;
    private readonly Level level;
    private readonly double z;
    private readonly Dictionary<string, PlanWall> walls;
    private readonly Dictionary<string, long> ids = [];
    private readonly HouseResources resources;
    private HashSet<string> warnings => resources.Warnings;
    internal PlanStory? Story { get; }
    private readonly bool createdLevel;
    private readonly long? viewId;
    internal long LevelId => level.Id.Value;
    internal double Elevation => level.ProjectElevation;

    internal object MeasureStory()
    {
        Close(Story!.Id, "project elevation", Elevation, Story.Elevation);
        return new { id = Story.Id, level_id = LevelId, level_name = level.Name, elevation_ft = Elevation,
            created_level = createdLevel, plan_view_id = planView?.Id.Value ?? viewId };
    }
    private const double Tol = 1.0 / 304.8; // 1 mm in internal feet
    private const double AngleTol = Math.PI / 720; // 0.25 degrees

    internal HousePlacement(Document doc, HousePlan plan, CancellationToken cancellation, HouseResources resources,
        PlanStory? story = null, bool createdLevel = false, long? viewId = null)
    {
        if (doc.IsFamilyDocument || !doc.IsModifiable) throw new InvalidOperationException("Expected a writable project transaction.");
        this.doc = doc;
        this.resources = resources;
        Story = story;
        this.createdLevel = createdLevel;
        this.viewId = viewId;
        this.plan = plan;
        this.cancellation = cancellation;
        level = Get<Level>(plan.LevelId);
        z = level.ProjectElevation;
        walls = plan.Walls.ToDictionary(w => w.Id);
    }

    private T Get<T>(long id) where T : Element => doc.GetElement(new ElementId(id)) as T
        ?? throw new InvalidOperationException($"Expected a {typeof(T).Name} with ID {id} in this document.");

    private static PlanPoint XY(XYZ p) => new(p.X, p.Y);
    private XYZ Point(PlanPoint p, double elevation = 0) => new(p.X, p.Y, z + elevation);
    private static double[] Coordinates(XYZ p) => [p.X, p.Y, p.Z];
    private static InvalidOperationException Error(string id, string message) => new($"Plan item '{id}'. {message}");

    private static void Close(string id, string field, double measured, double expected)
    {
        if (!double.IsFinite(measured) || Math.Abs(measured - expected) > Tol)
            throw Error(id, $"Expected {field} {expected:G8} ft, measured {measured:G8} ft. Tolerance is 1 mm.");
    }

    private static double Length(Element e, BuiltInParameter key) =>
        e.get_Parameter(key) is { HasValue: true, StorageType: StorageType.Double } p ? p.AsDouble()
            : throw new InvalidOperationException($"Element {e.Id.Value} has no readable {key} length. Select a compatible type.");

    private static void Offset(string id, Element e, BuiltInParameter key, double value)
    {
        double current = Length(e, key);
        if (Math.Abs(current - value) < 1e-9) return;
        var p = e.get_Parameter(key);
        if (p.IsReadOnly && Math.Abs(current - value) <= Tol) return;
        if (p.IsReadOnly || !p.Set(value)) throw Error(id, $"Cannot set {key} to {value:G8} ft on the new instance.");
    }

    private void Add(string id, Func<Element?> create)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            var e = create() ?? throw new InvalidOperationException("Revit did not create an element.");
            ids.Add(id, e.Id.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Cannot place '{id}'. {ex.Message}", ex);
        }
    }

    internal void Place(View active)
    {
        CheckExisting();
        ResolveTypes();
        PrepareSymbols(active);
        foreach (var w in plan.Walls)
        {
            var type = Get<WallType>(w.TypeId);
            if (type.Kind != WallKind.Basic) throw Error(w.Id, "Choose a Basic Wall type.");
            Close(w.Id, $"wall type {w.TypeId} thickness", type.Width, w.Thickness);
            Add(w.Id, () => Wall.Create(doc, Line.CreateBound(Point(w.Start), Point(w.End)), type.Id,
                level.Id, w.Height, 0, false, false));
        }
        foreach (var f in plan.Floors) Add(f.Id, () => CreateFloor(f));
        foreach (var stair in plan.Stairs.Where(s => s.TopStory == Story?.Id && s.GuardOffset.HasValue))
            CreateGuard(stair);
        foreach (var r in plan.Roofs) Add(r.Id, () => CreateRoof(r));
        doc.Regenerate();
        AlignHosts();
        AttachWalls();
        PlaceOpenings();
        PlaceFixtures();
        OrientInstances();
        foreach (var room in plan.Rooms)
        {
            Add(room.Id, () =>
            {
                var made = doc.Create.NewRoom(level, new UV(room.Point.X, room.Point.Y));
                made.Name = room.Name;
                return made;
            });
        }
    }

    private Floor CreateFloor(PlanFloor f)
    {
        var type = Get<FloorType>(f.TypeId);
        if (type.IsFoundationSlab) throw Error(f.Id, "Choose an architectural floor type.");
        if (f.Thickness.HasValue) CheckThickness(f.Id, type, f.Thickness.Value);
        CurveLoop Loop(PlanPoint[] corners)
        {
            var loop = new CurveLoop();
            for (int i = 0; i < corners.Length; i++)
                loop.Append(Line.CreateBound(Point(corners[i]), Point(corners[(i + 1) % corners.Length])));
            return loop;
        }
        List<CurveLoop> loops = [Loop(f.Boundary)];
        foreach (var stair in plan.Stairs.Where(s => s.TopFloor == f.Id)) loops.Add(Loop(stair.Opening()));
        if (!BoundaryValidation.IsValidHorizontalBoundary(loops))
            throw Error(f.Id, "The floor needs closed, nonintersecting boundaries.");
        var floor = Floor.Create(doc, loops, type.Id, level.Id);
        Offset(f.Id, floor, BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM, 0);
        return floor;
    }

    internal void Measure(List<object> elements)
    {
        cancellation.ThrowIfCancellationRequested();
        VerifyAssemblies();
        void Record(string id, string kind, object measurements)
        {
            cancellation.ThrowIfCancellationRequested();
            var element = Get<Element>(ids[id]);
            elements.Add(new { source_id = id, element_id = ids[id], unique_id = element.UniqueId,
                kind, story = Story?.Id, level_id = LevelId, measurements });
        }
        foreach (var w in plan.Walls) Record(w.Id, "wall", MeasureWall(w));
        foreach (var f in plan.Floors) Record(f.Id, "floor", MeasureFloor(f));
        foreach (var s in plan.Stairs.Where(s => s.Story == Story?.Id)) Record(s.Id, "stair", MeasureStair(s));
        foreach (var r in plan.Roofs) Record(r.Id, "roof", MeasureRoof(r));
        foreach (var d in plan.Doors) Record(d.Id, "door", MeasureDoor(d));
        foreach (var w in plan.Windows) Record(w.Id, "window", MeasureWindow(w));
        foreach (var f in plan.Fixtures) Record(f.Id, f.Kind, MeasureFixture(f));
        foreach (var r in plan.Rooms) Record(r.Id, "room", MeasureRoom(r));
    }

    private object MeasureWall(PlanWall w)
    {
        var wall = Get<Wall>(ids[w.Id]);
        if (wall.LevelId != level.Id || wall.GetTypeId().Value != w.TypeId
            || wall.CrossSection != WallCrossSection.Vertical
            || wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.AsInteger() != (int)WallLocationLine.WallCenterline
            || wall.Location is not LocationCurve { Curve: Line line })
            throw Error(w.Id, "Expected a vertical centerline wall of the requested type and level.");
        XYZ start = line.GetEndPoint(0), end = line.GetEndPoint(1);
        if (start.DistanceTo(Point(w.End)) < start.DistanceTo(Point(w.Start))) (start, end) = (end, start);
        Close(w.Id, "start displacement", start.DistanceTo(Point(w.Start)), 0);
        Close(w.Id, "end displacement", end.DistanceTo(Point(w.End)), 0);
        Close(w.Id, "wall thickness", wall.Width, w.Thickness);
        Close(w.Id, "base offset", Length(wall, BuiltInParameter.WALL_BASE_OFFSET), 0);
        double height = Length(wall, BuiltInParameter.WALL_USER_HEIGHT_PARAM);
        if (w.TopRoof == null) Close(w.Id, "height", height, w.Height);
        VerifyAttachment(w, wall);
        string exterior = Along(w.Id, wall.Orientation, w.Normal("left")) ? "left" : "right";
        if (w.Exterior != null && exterior != w.Exterior)
            throw Error(w.Id, $"The wall exterior ended on the {exterior}. Expected {w.Exterior}.");
        if (w.Exterior == null && wall.WallType.GetCompoundStructure()?.LayerCount > 1)
            warnings.Add($"{w.Id} is a layered wall without a specified exterior. Verify its {exterior} exterior.");
        return new
        {
            type_id = wall.GetTypeId().Value, start_ft = Coordinates(start), end_ft = Coordinates(end),
            thickness_ft = wall.Width, height_ft = height, top_roof = w.TopRoof, exterior, exterior_axis = Coordinates(wall.Orientation)
        };
    }

    private object MeasureFloor(PlanFloor f)
    {
        var floor = Get<Floor>(ids[f.Id]);
        if (floor.LevelId != level.Id || floor.GetTypeId().Value != f.TypeId || !SameBoundary(floor, f.Boundary,
            plan.Stairs.Where(s => s.TopFloor == f.Id).ToArray()))
            throw Error(f.Id, "The resulting slab type, level or boundary changed.");
        return MeasureSlab(f.Id, floor, z, f.Thickness);
    }

    private object MeasureRoom(PlanRoom r)
    {
        var room = Get<Room>(ids[r.Id]);
        string name = room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? "";
        if (room.LevelId != level.Id || name != r.Name || room.Area <= 0 || room.Location is not LocationPoint seed
            || !ContainsSeed(room, r.Point))
            throw Error(r.Id, $"The seed {r.Point} did not resolve to a distinct enclosed room with the requested name.");
        Close(r.Id, "room seed displacement", (XY(seed.Point) - r.Point).Length(), 0);
        return new
        {
            name, number = room.Number, seed_ft = Coordinates(seed.Point),
            area_sq_ft = room.Area, perimeter_ft = room.Perimeter
        };
    }
}
