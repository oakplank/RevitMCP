using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Symbol faces are in local coordinates. Keep the original Reference:
    // copies from GetInstanceGeometry cannot host an associative placement.
    private static Reference HostSurface(Element host, XYZ point, XYZ direction, string? key, CancellationToken token)
    {
        var hits = new List<Reference>();
        void Find(GeometryElement? geometry, Transform t, int depth)
        {
            if (geometry == null || depth > 12) return;
            foreach (var item in geometry)
            {
                token.ThrowIfCancellationRequested();
                if (item is GeometryInstance child)
                    Find(child.GetSymbolGeometry(), t.Multiply(child.Transform), depth + 1);
                if (item is not Solid solid) continue;
                foreach (Face face in solid.Faces)
                {
                    if (face is not PlanarFace plane || plane.Reference is not Reference reference ||
                        Math.Abs(t.OfVector(plane.FaceNormal).DotProduct(direction)) > 1e-7) continue;
                    if (key != null && reference.ConvertToStableRepresentation(host.Document) != key) continue;
                    using var hit = plane.Project(t.Inverse.OfPoint(point));
                    if (hit != null && t.OfPoint(hit.XYZPoint).DistanceTo(point) <= ModelTolerance)
                        hits.Add(reference);
                }
            }
        }
        using var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
        Find(host.get_Geometry(options), Transform.Identity, 0);
        if (hits.Count != 1)
            throw new ArgumentException($"Expected one planar face at this point on {host.Id}, found {hits.Count}. " +
                "Check point, offset, reference_direction tangent to the face and host_face from get_geometry_references.");
        return hits[0];
    }

    private static BimResult PlaceFamilies(Document doc, Level level, JsonElement args, double scale, CancellationToken token)
    {
        var type = Required<FamilySymbol>(doc, args, "type_id");
        var placement = type.Family.FamilyPlacementType;
        if (type.Category?.CategoryType != CategoryType.Model || placement is not (FamilyPlacementType.OneLevelBased or
            FamilyPlacementType.OneLevelBasedHosted or FamilyPlacementType.WorkPlaneBased))
            throw new ArgumentException($"Unsupported placement {placement}. Use a loaded point-based model family.");
        bool opening = type.Category.BuiltInCategory is BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows;
        bool faceBased = placement == FamilyPlacementType.WorkPlaneBased;
        bool hosted = placement != FamilyPlacementType.OneLevelBased;
        if (!type.IsActive) type.Activate();
        doc.Regenerate();
        var items = new List<FamilyInstance>();
        var expected = new Dictionary<ElementId, (JsonElement Row, XYZ Point, ElementId? Host, XYZ? Facing)>();
        foreach (var row in args.GetProperty("placements").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            double offset = Distance(row, "offset", scale);
            var site = XYAt(row.GetProperty("point"), scale, level.ProjectElevation + offset);
            if (row.TryGetProperty("host_id", out _) != hosted || !faceBased &&
                (row.TryGetProperty("host_face", out _) || row.TryGetProperty("reference_direction", out _)))
                throw new ArgumentException($"Check host_id and face options for {placement} placement.");
            if (row.TryGetProperty("rotation_degrees", out _) && (hosted ||
                row.TryGetProperty("hand_flipped", out _) || row.TryGetProperty("facing_flipped", out _)))
                throw new ArgumentException("Rotation requires an unhosted family. Use a separate edit to flip it.");
            var host = hosted ? Required<Element>(doc, row, "host_id") : null;
            FamilyInstance item;
            XYZ? facing = null;
            if (faceBased)
            {
                if (!row.TryGetProperty("reference_direction", out var tangent))
                    throw new ArgumentException("For work plane placement supply a tangent XYZ reference_direction.");
                var direction = Vector(tangent).Normalize();
                if (direction.IsZeroLength()) throw new ArgumentException("Use a nonzero reference_direction.");
                var reference = HostSurface(host!, site, direction, Text(row, "host_face"), token);
                item = doc.Create.NewFamilyInstance(reference, site, direction, type);
            }
            else if (host != null)
            {
                if (opening)
                {
                    if (host is not Wall { Location: LocationCurve { Curve: Line axis } } ||
                        type.Category.BuiltInCategory == BuiltInCategory.OST_Windows && !row.TryGetProperty("offset", out _))
                        throw new ArgumentException("Use a straight host wall. Windows need an explicit sill offset above level.");
                    using var hit = axis.Project(site);
                    if (hit == null || !axis.IsInside(hit.Parameter) ||
                        new XYZ(site.X - hit.XYZPoint.X, site.Y - hit.XYZPoint.Y, 0).GetLength() > ModelTolerance)
                        throw new ArgumentException($"The opening point must lie on the axis of wall {host.Id} within 1 mm.");
                }
                item = doc.Create.NewFamilyInstance(site, type, host, level, StructuralType.NonStructural);
                if (opening) SetLength(item, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM, offset);
            }
            else
            {
                item = doc.Create.NewFamilyInstance(site, type, level, StructuralType.NonStructural);
                if (item.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM) is { IsReadOnly: false })
                    SetLength(item, BuiltInParameter.INSTANCE_ELEVATION_PARAM, offset);
            }
            if (row.TryGetProperty("rotation_degrees", out var rotation))
            {
                double radians = rotation.GetDouble() * Math.PI / 180;
                facing = Transform.CreateRotation(XYZ.BasisZ, radians).OfVector(item.FacingOrientation);
                ElementTransformUtils.RotateElement(doc, item.Id, Line.CreateUnbound(site, XYZ.BasisZ), radians);
            }
            if (row.TryGetProperty("hand_flipped", out var hand) && item.HandFlipped != hand.GetBoolean() &&
                (!item.CanFlipHand || !item.flipHand())) throw new ArgumentException($"Type {type.Id} cannot flip hand.");
            if (row.TryGetProperty("facing_flipped", out var face) && item.FacingFlipped != face.GetBoolean() &&
                (!item.CanFlipFacing || !item.flipFacing())) throw new ArgumentException($"Type {type.Id} cannot flip facing.");
            if (Text(row, "mark") is string mark &&
                item.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark) != true)
                throw new ArgumentException("Could not set mark.");
            items.Add(item);
            expected.Add(item.Id, (row, site, host?.Id, facing));
        }

        return Batch(items, item =>
        {
            var (row, point, host, facing) = expected[item.Id];
            var id = item.Id.Value;
            if (item.GetTypeId() != type.Id || item.Location is not LocationPoint location ||
                !faceBased && item.LevelId != level.Id || host != null && item.Host?.Id != host ||
                faceBased && item.HostFace?.ElementId != host)
                throw new InvalidOperationException($"Check type, point, level and host for {id}.");
            CheckDistance($"Instance {id} position", point.DistanceTo(location.Point), 0);
            string? mark = item.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString();
            if (Text(row, "mark") is string label && label != mark ||
                row.TryGetProperty("hand_flipped", out var hand) && item.HandFlipped != hand.GetBoolean() ||
                row.TryGetProperty("facing_flipped", out var face) && item.FacingFlipped != face.GetBoolean() ||
                facing != null && !facing.IsAlmostEqualTo(item.FacingOrientation))
                throw new InvalidOperationException($"Check final mark and orientation of {id}.");
            bool? clash = null;
            if (faceBased && host != null && ElementIntersectsFilter.IsElementSupported(item))
            {
                using var filter = new ElementIntersectsElementFilter(item);
                clash = filter.PassesFilter(doc, host);
            }
            if (Flag(row, "require_clear_host") && clash != false)
                throw new InvalidOperationException($"Could not confirm that instance {id} clears its support. Inspect the cutout and face.");
            using var box = item.get_BoundingBox(null);
            return new
            {
                element_id = id, unique_id = item.UniqueId, type_id = type.Id.Value, host_id = item.Host?.Id.Value,
                level_id = IdValue(item.LevelId), family = type.FamilyName, mark, point_ft = Point(location.Point),
                bounds_ft = box == null ? null : new { min = Point(box.Min), max = Point(box.Max) },
                hand_flipped = item.HandFlipped, facing_flipped = item.FacingFlipped, host_interference = clash,
                hand_axis = Point(item.HandOrientation), facing_axis = Point(item.FacingOrientation),
                opening = opening ? WallOpening.Require(item, mark ?? $"Instance {id}") : null
            };
        }, token);
    }
}
