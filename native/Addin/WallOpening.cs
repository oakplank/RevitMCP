using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

// Host membership alone cannot tell if a family actually cut its wall.
// Sample only the host, never the leaf, frame or other nearby elements.
internal sealed record WallOpening(string Status, int Blocked, int Samples, bool? Listed, string? Reason)
{
    internal object Report() => new
    {
        status = Status, blocked_samples = Blocked, total_samples = Samples,
        listed_as_insert = Listed, reason = Reason
    };

    internal static WallOpening Inspect(Element element)
    {
        if (element is not FamilyInstance { Host: Wall wall, Location: LocationPoint location } f ||
            f.Category?.Id.Value is not ((long)BuiltInCategory.OST_Doors or (long)BuiltInCategory.OST_Windows))
            return new("unknown", 0, 0, null, "Select a wall-hosted door or window.");
        bool listed = wall.FindInserts(true, true, true, true).Contains(f.Id);
        WallOpening Unknown(string reason) => new("unknown", 0, 0, listed, reason);
        if (wall.WallType.Kind != WallKind.Basic || wall.Location is not LocationCurve { Curve: Line axis } ||
            wall.CrossSection != WallCrossSection.Vertical)
            return Unknown("Only straight, vertical basic walls support this test.");
        double Size(BuiltInParameter key)
        {
            foreach (var candidate in new Element[] { f, f.Symbol })
                if (candidate.get_Parameter(key) is { StorageType: StorageType.Double, HasValue: true } p && p.AsDouble() > 0)
                    return p.AsDouble();
            return 0;
        }
        double width = Size(BuiltInParameter.FAMILY_WIDTH_PARAM), height = Size(BuiltInParameter.FAMILY_HEIGHT_PARAM);
        if (width <= 0 || height <= 0) return Unknown("No nominal width or height.");
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine };
        using var geometry = wall.get_Geometry(options);
        if (geometry == null) return Unknown("Wall geometry unavailable.");
        var solids = geometry.OfType<Solid>().Where(s => s.Faces.Size > 0 && Math.Abs(s.Volume) > 1e-9).ToArray();
        if (solids.Length == 0) return Unknown("No solid wall geometry.");
        using var settings = new SolidCurveIntersectionOptions();
        var reach = wall.Orientation.Normalize() * (wall.Width + 0.25);
        int blocked = 0;
        foreach (double x in new[] { -0.25, 0, 0.25 })
        foreach (double z in new[] { 0.25, 0.5, 0.75 })
        {
            var p = location.Point + axis.Direction * (width * x) + XYZ.BasisZ * (height * z);
            using var probe = Line.CreateBound(p - reach, p + reach);
            foreach (var solid in solids)
            {
                using var segments = solid.IntersectWithCurve(probe, settings);
                if (segments.SegmentCount == 0) continue;
                blocked++;
                break;
            }
        }
        return new(blocked == 9 ? "blocked" : blocked > 0 ? "partial" : listed ? "open" : "unconfirmed",
            blocked, 9, listed, blocked > 0 ? "Wall material crosses the nominal opening." :
            listed ? null : "Sample points are clear, but Revit did not list this family as a wall insert.");
    }

    internal static object Require(FamilyInstance instance, string label)
    {
        var check = Inspect(instance);
        if (check.Status != "open")
            throw new InvalidOperationException($"{label} type {instance.GetTypeId().Value} on wall {instance.Host?.Id.Value}: " +
                $"opening {check.Status} ({check.Blocked}/{check.Samples} paths blocked). {check.Reason} " +
                "Check host thickness, insertion and family cut. Try another compatible wall-hosted type.");
        return check.Report();
    }
}

internal static partial class ModelTools
{
    private static BimResult RepairOpening(Document doc, JsonElement args)
    {
        var door = Required<FamilyInstance>(doc, args, "element_id");
        CheckEditable(door);
        var before = WallOpening.Inspect(door);
        if (before.Status != "blocked" || door.Host is not Wall host || door.Location is not LocationPoint start)
            throw new ArgumentException("Repair requires a fully blocked door or window. Inspect check_wall_openings first.");
        var original = door.Symbol;
        var alternate = Required<FamilySymbol>(doc, args, "temporary_type_id");
        if (alternate.Family.Id != original.Family.Id || alternate.Id == original.Id || !door.IsValidType(alternate.Id))
            throw new ArgumentException("Choose a different compatible type in the same family from list_compatible_types.");
        var uid = door.UniqueId;
        var point = start.Point;
        var level = door.LevelId;
        var hand = door.HandOrientation;
        var facing = door.FacingOrientation;
        var flips = (door.HandFlipped, door.FacingFlipped, door.Mirrored);
        var values = door.Parameters.Cast<Parameter>().Where(p => !p.IsReadOnly)
            .Select(p => (p.Id, p.Definition.Name, Value: Raw(p))).ToArray();

        // Switching a family type makes Revit recalculate the opening. Never
        // replace the instance or leave an intermediate size in the document.
        foreach (var type in new[] { alternate, original })
        {
            if (door.ChangeTypeId(type.Id) != ElementId.InvalidElementId)
                throw new InvalidOperationException("Revit would replace this instance. Repair cancelled.");
            doc.Regenerate();
        }
        object Verify()
        {
            if (door.UniqueId != uid || door.Symbol.Id != original.Id || door.Host?.Id != host.Id || door.LevelId != level ||
                door.Location is not LocationPoint p || !point.IsAlmostEqualTo(p.Point) ||
                !hand.IsAlmostEqualTo(door.HandOrientation) || !facing.IsAlmostEqualTo(door.FacingOrientation) ||
                flips != (door.HandFlipped, door.FacingFlipped, door.Mirrored))
                throw new InvalidOperationException("Repair changed identity, placement or orientation.");
            var parameters = door.Parameters.Cast<Parameter>().Where(v => !v.IsReadOnly).ToDictionary(v => v.Id);
            foreach (var saved in values)
                if (!parameters.TryGetValue(saved.Id, out var current) || !Equals(saved.Value, Raw(current)))
                    throw new InvalidOperationException($"Repair changed parameter {saved.Name}.");
            var after = WallOpening.Require(door, $"Element {door.Id.Value}");
            return new { element_id = door.Id.Value, unique_id = uid, host_id = host.Id.Value, type_id = original.Id.Value,
                before = before.Report(), after, verified_parameters = values.Length };
        }
        return new(Verify, [door.Id.Value, host.Id.Value], ResultIds: [door.Id]);
    }
}
