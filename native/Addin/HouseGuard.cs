using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMCP.Addin;

internal sealed partial class HousePlacement
{
    // Reject an existing placement before activating symbols or drawing anything.
    // This path creates new elements only. It never deletes or replaces an old one.
    private void CheckExisting()
    {
        var ends = plan.Walls.SelectMany(w => new[] { w.Start, w.End }).ToArray();
        using var box = new Outline(
            new XYZ(ends.Min(p => p.X) - Tol, ends.Min(p => p.Y) - Tol, z),
            new XYZ(ends.Max(p => p.X) + Tol, ends.Max(p => p.Y) + Tol, z + plan.Walls.Max(w => w.Height)));
        using var existing = new FilteredElementCollector(doc);
        foreach (var wall in existing.OfClass(typeof(Wall)).WherePasses(new BoundingBoxIntersectsFilter(box)).Cast<Wall>())
        {
            cancellation.ThrowIfCancellationRequested();
            if (wall.Location is not LocationCurve { Curve: Line line }) continue;
            using var bounds = wall.get_BoundingBox(null);
            var a = XY(line.GetEndPoint(0));
            var b = XY(line.GetEndPoint(1));
            foreach (var w in plan.Walls)
            {
                if (bounds != null && (bounds.Max.Z <= z + Tol || bounds.Min.Z >= z + w.Height - Tol)) continue;
                var u = w.Direction();
                double s = (a - w.Start).Dot(u), t = (b - w.Start).Dot(u);
                if (Math.Abs((a - w.Start).Dot(u.Left())) <= Tol && Math.Abs((b - w.Start).Dot(u.Left())) <= Tol
                    && Math.Min(Math.Max(s, t), w.Length()) - Math.Max(Math.Min(s, t), 0) > Tol)
                    throw Error(w.Id, $"The axis overlaps existing wall {wall.Id.Value}. No replacement is allowed.");
            }
        }
        if (plan.Rooms.Length > 0)
        {
            using var rooms = new FilteredElementCollector(doc);
            foreach (var room in rooms.OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>())
            {
                if (room.LevelId != level.Id || room.Location is not LocationPoint location) continue;
                foreach (var r in plan.Rooms)
                    if ((XY(location.Point) - r.Point).Length() <= Tol || ContainsSeed(room, r.Point))
                        throw Error(r.Id, $"Existing room {room.Id.Value} already occupies this seed.");
            }
        }
        if (plan.Floors.Length > 0)
        {
            using var floors = new FilteredElementCollector(doc);
            foreach (var floor in floors.OfClass(typeof(Floor)).Cast<Floor>())
            {
                if (floor.LevelId != level.Id || Math.Abs(Length(floor, BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)) > Tol)
                    continue;
                foreach (var f in plan.Floors)
                    if (SameBoundary(floor, f.Boundary)) throw Error(f.Id, $"Floor {floor.Id.Value} has the same boundary.");
            }
        }
        if (plan.Roofs.Length > 0)
        {
            using var roofs = new FilteredElementCollector(doc);
            foreach (var roof in roofs.OfClass(typeof(FootPrintRoof)).Cast<FootPrintRoof>())
            {
                using var bounds = roof.get_BoundingBox(null);
                foreach (var r in plan.Roofs)
                {
                    if (bounds != null && (bounds.Max.Z <= z + r.Underside + Tol ||
                        bounds.Min.Z >= z + r.Underside + r.Rise + r.Thickness * Math.Sqrt(1 + r.Pitch * r.Pitch) - Tol)) continue;
                    if (SameBoundary(roof, r.Boundary)) throw Error(r.Id, $"Roof {roof.Id.Value} occupies this footprint.");
                }
            }
        }
        if (plan.Fixtures.Length == 0) return;
        using var shapes = new FilteredElementCollector(doc);
        foreach (var shape in shapes.OfClass(typeof(DirectShape)).Cast<DirectShape>())
            foreach (var f in plan.Fixtures)
                if (HouseProxy.Occupies(shape, f, z)) throw Error(f.Id, $"Schematic fixture {shape.Id.Value} already occupies this point.");
        var categories = plan.Fixtures.Where(f => f.Representation == "family").GroupBy(f => Get<FamilySymbol>(f.TypeId).Category.Id)
            .ToDictionary(g => g.Key, g => g.Select(f => (f.Id, Point: Point(f.Point, f.Elevation))).ToArray());
        if (categories.Count == 0) return;
        using var instances = new FilteredElementCollector(doc);
        foreach (var instance in instances.OfClass(typeof(FamilyInstance))
            .WherePasses(new ElementMulticategoryFilter(categories.Keys.ToArray())))
        {
            cancellation.ThrowIfCancellationRequested();
            if (instance.Location is not LocationPoint location) continue;
            foreach (var f in categories[instance.Category.Id])
                if (location.Point.DistanceTo(f.Point) <= Tol)
                    throw Error(f.Id, $"Instance {instance.Id.Value} already occupies this insertion point.");
        }
    }

    private bool ContainsSeed(Room room, PlanPoint seed) => room.Area > 0 && room.IsPointInRoom(
        Point(seed, room.BaseOffset + Math.Min(0.5, room.UnboundedHeight / 2)));

    private bool SameBoundary(Floor floor, PlanPoint[] expected, PlanStair[]? stairs = null)
    {
        if (doc.GetElement(floor.SketchId) is not Sketch sketch) return false;
        var loops = sketch.Profile.Cast<CurveArray>().ToArray();
        bool Has(PlanPoint[] loop) => loops.Any(c => c.Size == loop.Length && SameEdges(c.Cast<Curve>(), loop));
        return Has(expected) && (stairs == null || loops.Length == stairs.Length + 1 && stairs.All(s => Has(s.Opening())));
    }

    private static bool SameBoundary(FootPrintRoof roof, PlanPoint[] expected)
    {
        ModelCurveArrArray profiles = roof.GetProfiles();
        var loops = profiles.Cast<ModelCurveArray>().ToArray();
        if (loops.Length != 1 || loops[0].Size != expected.Length) return false;
        return SameEdges(loops[0].Cast<ModelCurve>().Select(e => e.GeometryCurve), expected);
    }

    private static int EdgeIndex(Curve curve, PlanPoint[] boundary)
    {
        if (curve is not Line) return -1;
        var first = XY(curve.GetEndPoint(0));
        var last = XY(curve.GetEndPoint(1));
        for (int i = 0; i < boundary.Length; i++)
        {
            PlanPoint a = boundary[i], b = boundary[(i + 1) % boundary.Length];
            if ((a - first).Length() <= Tol && (b - last).Length() <= Tol
                || (a - last).Length() <= Tol && (b - first).Length() <= Tol) return i;
        }
        return -1;
    }

    private static bool SameEdges(IEnumerable<Curve> curves, PlanPoint[] expected) =>
        curves.Select(c => EdgeIndex(c, expected)).Order().SequenceEqual(Enumerable.Range(0, expected.Length));
}
