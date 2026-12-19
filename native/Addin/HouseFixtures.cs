using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace RevitMCP.Addin;

internal sealed partial class HousePlacement
{
    private readonly Dictionary<string, long> fixtureHosts = [];

    private void CheckFixtureType(PlanFixture f)
    {
        if (f.Anchor != "insertion") throw Error(f.Id, "A family fixture needs an insertion-point anchor.");
        var type = Get<FamilySymbol>(f.TypeId);
        var category = type.Category?.BuiltInCategory;
        if (type.Category?.CategoryType != CategoryType.Model || category is BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows)
            throw Error(f.Id, $"Choose a model fixture type for {f.Kind}.");
        if (f.Kind.ToLowerInvariant() is "toilet" or "lavatory" or "sink" or "vanity sink" or "kitchen sink" or "tub" or "shower" or "shower tray"
            && category != BuiltInCategory.OST_PlumbingFixtures)
            throw Error(f.Id, $"Choose a Plumbing Fixtures type for {f.Kind}. Type {f.TypeId} is {type.Category.Name}.");
        if (category == BuiltInCategory.OST_PlumbingFixtures)
        {
            var match = FixtureKind.Matches(f.Kind, type.FamilyName);
            if (match == false) throw Error(f.Id, $"Type {f.TypeId} is '{type.FamilyName}', which conflicts with '{f.Kind}'. Check match_house_types.");
            if (match == null) warnings.Add($"Check {f.Id}: family '{type.FamilyName}' could not be confirmed as '{f.Kind}' from its name.");
        }
        var placement = type.Family.FamilyPlacementType;
        if (placement == FamilyPlacementType.OneLevelBased && f.Wall != null)
            throw Error(f.Id, "A level-based fixture does not accept a wall host. Omit wall or select a hosted type.");
        if (placement is not (FamilyPlacementType.OneLevelBased or FamilyPlacementType.OneLevelBasedHosted or FamilyPlacementType.WorkPlaneBased))
            throw Error(f.Id, $"Fixture type {f.TypeId} uses unsupported {placement} placement. Choose a point-based family.");
        if (plan.Fixtures.Any(other => other.TypeId == f.TypeId && other.FrontOffset.HasValue
            && f.FrontOffset.HasValue && f.FrontOffset != other.FrontOffset))
            throw Error(f.Id, $"Conflicting front offsets for type {f.TypeId}.");
    }

    private void PlaceFixtures()
    {
        if (plan.Fixtures.Length == 0) return;
        foreach (var f in plan.Fixtures)
        {
            if (f.Representation == "geometry")
            {
                if (f.Wall != null) throw Error(f.Id, "Schematic fixtures cannot be wall hosted.");
                Add(f.Id, () => HouseProxy.Create(doc, f, z));
                warnings.Add("Geometry fixtures are unconnected schematic shapes. They have no family, plumbing connectors or hosted constraints.");
            }
            else Add(f.Id, () => CreateFixture(f));
        }
        doc.Regenerate();
    }

    private FamilyInstance CreateFixture(PlanFixture f)
    {
        var type = Get<FamilySymbol>(f.TypeId);
        var placement = type.Family.FamilyPlacementType;
        var point = Point(f.Point, f.Elevation);
        FamilyInstance instance;
        if (placement == FamilyPlacementType.OneLevelBased)
        {
            instance = doc.Create.NewFamilyInstance(point, type, level, StructuralType.NonStructural);
        }
        else if (placement == FamilyPlacementType.OneLevelBasedHosted && f.Wall != null)
        {
            var wall = Get<Wall>(ids[f.Wall]);
            fixtureHosts.Add(f.Id, wall.Id.Value);
            instance = doc.Create.NewFamilyInstance(point, type, wall, level, StructuralType.NonStructural);
        }
        else
        {
            var (host, face, hit, normal) = FixtureFace(f);
            fixtureHosts.Add(f.Id, host.Id.Value);
            if (placement == FamilyPlacementType.WorkPlaneBased)
            {
                var facing = f.WantedFacing();
                // Local X is tangent to the face. On a vertical wall, local Y points up.
                var tangent = f.Wall == null ? new XYZ(facing.Y, -facing.X, 0) : XYZ.BasisZ.CrossProduct(normal).Normalize();
                instance = doc.Create.NewFamilyInstance(face, hit, tangent, type);
                if (f.Wall == null && Math.Abs(f.Elevation) > Tol)
                    Offset(f.Id, instance, BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM, f.Elevation);
                return instance;
            }
            instance = doc.Create.NewFamilyInstance(point, type, host, level, StructuralType.NonStructural);
        }
        if (instance.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM) is { IsReadOnly: false })
            Offset(f.Id, instance, BuiltInParameter.INSTANCE_ELEVATION_PARAM, f.Elevation);
        return instance;
    }

    private (Element Host, Reference Face, XYZ Hit, XYZ Normal) FixtureFace(PlanFixture f)
    {
        var hits = new List<(Element, Reference, XYZ, XYZ)>();
        var target = Point(f.Point, f.Wall == null ? 0 : f.Elevation);
        void Check(Element host, IEnumerable<Reference> refs)
        {
            foreach (var reference in refs)
            {
                if (host.GetGeometryObjectFromReference(reference) is not PlanarFace face) continue;
                using var hit = face.Project(target);
                if (hit != null && hit.XYZPoint.DistanceTo(target) <= Tol)
                    hits.Add((host, reference, hit.XYZPoint, face.FaceNormal));
            }
        }
        if (f.Wall != null)
        {
            var wall = Get<Wall>(ids[f.Wall]);
            Check(wall, HostObjectUtils.GetSideFaces(wall, ShellLayerType.Exterior));
            Check(wall, HostObjectUtils.GetSideFaces(wall, ShellLayerType.Interior));
        }
        else
        {
            foreach (var item in plan.Floors)
            {
                var floor = Get<Floor>(ids[item.Id]);
                Check(floor, HostObjectUtils.GetTopFaces(floor));
            }
        }
        if (hits.Count != 1)
            throw Error(f.Id, $"Found {hits.Count} candidate hosts. Use a point on one wall finish face or inside one new floor.");
        return hits[0];
    }

    private static void OrientFixture(PlanFixture f, FamilyInstance instance)
    {
        var expected = f.WantedFacing();
        if (f.Wall != null)
        {
            Face(f.Id, instance, expected);
            return;
        }
        var actual = XY(instance.FacingOrientation.Normalize());
        if (actual.Length() < Math.Cos(AngleTol))
            throw Error(f.Id, $"Type {f.TypeId} has no horizontal facing axis. Choose a different placement family.");
        double delta = Math.Atan2(actual.Left().Dot(expected), actual.Dot(expected));
        if (Math.Abs(delta) < 1e-10) return;
        if (instance.Location is not LocationPoint point) throw Error(f.Id, "The family must have a point origin.");
        using var axis = Line.CreateBound(point.Point, point.Point + XYZ.BasisZ);
        ElementTransformUtils.RotateElement(instance.Document, instance.Id, axis, delta);
    }

    private string[]? IntersectingWalls(PlanFixture fixture, FamilyInstance instance)
    {
        if (!ElementIntersectsFilter.IsElementSupported(instance)) return null;
        var candidates = plan.Walls.Where(w => w.Id != fixture.Wall)
            .ToDictionary(w => new ElementId(ids[w.Id]), w => w.Id);
        if (candidates.Count == 0) return [];
        using var walls = new FilteredElementCollector(doc, candidates.Keys.ToList());
        using var filter = new ElementIntersectsElementFilter(instance);
        var hits = walls.WherePasses(filter).ToElementIds().Select(id => candidates[id]).Order().ToArray();
        if (hits.Length > 0)
            warnings.Add($"Check {fixture.Id}: the loaded fixture intersects wall(s) {string.Join(", ", hits)}. Check its insertion point, offset and orientation.");
        return hits;
    }

    private object MeasureFixture(PlanFixture f)
    {
        if (f.Representation == "geometry") return HouseProxy.Measure(Get<DirectShape>(ids[f.Id]), f, z);
        var instance = Get<FamilyInstance>(ids[f.Id]);
        if (f.Wall == null && instance.Symbol.Family.FamilyPlacementType == FamilyPlacementType.WorkPlaneBased &&
            instance.Location is LocationPoint anchor && Math.Abs(anchor.Point.Z - z - f.Elevation) > Tol)
            throw Error(f.Id, $"This family stayed at {anchor.Point.Z - z:G8} ft above level on its floor host. " +
                $"Requested {f.Elevation:G8} ft. Choose a compatible type or place it separately on the actual support face.");
        var point = Insertion(f.Id, instance, f.TypeId, Point(f.Point, f.Elevation));
        if (fixtureHosts.TryGetValue(f.Id, out var hostId))
        {
            if (instance.Host?.Id.Value != hostId) throw Error(f.Id, $"Expected host {hostId}.");
            if (instance.Symbol.Family.FamilyPlacementType == FamilyPlacementType.WorkPlaneBased
                && instance.HostFace?.ElementId.Value != hostId)
                throw Error(f.Id, $"The fixture is no longer attached to a face on {hostId}.");
        }
        else if (instance.LevelId != level.Id) throw Error(f.Id, "The fixture changed levels.");
        var facing = instance.FacingOrientation;
        if (!Along(f.Id, facing, f.WantedFacing())) throw Error(f.Id, "The final fixture facing is reversed.");
        if (instance.Mirrored && f.FrontOffset is not (null or 0 or 180))
            throw Error(f.Id, "A mirrored instance needs separate front verification. Choose an unmirrored placement.");
        var front = f.MeasuredFront(XY(facing));
        using var box = instance.get_BoundingBox(null);
        if (!f.FrontOffset.HasValue)
            warnings.Add($"Type {f.TypeId} reports only its Revit facing axis. Inspect the front in plan and supply front_offset_degrees before committing.");
        return new
        {
            type_id = instance.GetTypeId().Value, family_name = instance.Symbol.FamilyName,
            type_name = ((Element)instance.Symbol).Name, host_id = instance.Host?.Id.Value,
            insertion_ft = Coordinates(point), elevation_ft = point.Z - z,
            bounds_ft = box == null ? null : new { min = Coordinates(box.Min), max = Coordinates(box.Max) },
            intersects_walls = IntersectingWalls(f, instance),
            facing_axis = Coordinates(facing), front_offset_degrees = f.FrontOffset,
            front_along_facing = f.FrontOffset switch { 0 => true, 180 => false, _ => (bool?)null },
            angle_degrees = (Math.Atan2(front.Y, front.X) * 180 / Math.PI + 360) % 360,
            evidence = f.FrontOffset.HasValue ? "calibrated_facing_axis" : "facing_axis_only"
        };
    }
}
