using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace RevitMCP.Addin;

internal sealed partial class HousePlacement
{
    private ViewPlan? planView;
    private readonly Dictionary<(long TypeId, bool IsDouble), HouseDoorAxes> calibration = [];
    private readonly HashSet<string> arcsBefore = [];

    private void PrepareSymbols(View active)
    {
        if (plan.Doors.Length > 0)
        {
            using var views = new FilteredElementCollector(doc);
            planView = views.OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .Where(v => !v.IsTemplate && v.GenLevel?.Id == level.Id && v.ViewType == ViewType.FloorPlan)
                .OrderByDescending(v => v.Id == active.Id).ThenBy(v => v.Id.Value).FirstOrDefault();
        }
        foreach (var d in plan.Doors) Size(d.Id, d.TypeId, true, d.Width, d.Height);
        foreach (var w in plan.Windows) Size(w.Id, w.TypeId, false, w.Width, w.Height);
        foreach (var f in plan.Fixtures.Where(f => f.Representation == "family")) CheckFixtureType(f);
        foreach (long typeId in plan.Doors.Select(d => d.TypeId).Concat(plan.Windows.Select(w => w.TypeId))
            .Concat(plan.Fixtures.Where(f => f.Representation == "family").Select(f => f.TypeId)).Distinct())
        {
            cancellation.ThrowIfCancellationRequested();
            var symbol = Get<FamilySymbol>(typeId);
            if (!symbol.IsActive) symbol.Activate();
        }
    }

    private (double Width, double Height) Size(string id, long typeId, bool door, double width, double height)
    {
        var symbol = Get<FamilySymbol>(typeId);
        var category = door ? BuiltInCategory.OST_Doors : BuiltInCategory.OST_Windows;
        if (symbol.Category?.Id.Value != (long)category
            || symbol.Family.FamilyPlacementType != FamilyPlacementType.OneLevelBasedHosted)
            throw Error(id, $"Type {typeId} must be a wall-hosted {category} family.");
        double w = Length(symbol, door ? BuiltInParameter.DOOR_WIDTH : BuiltInParameter.WINDOW_WIDTH);
        double h = Length(symbol, door ? BuiltInParameter.DOOR_HEIGHT : BuiltInParameter.WINDOW_HEIGHT);
        Close(id, $"type {typeId} width", w, width);
        Close(id, $"type {typeId} height", h, height);
        return (w, h);
    }

    private void PlaceOpenings()
    {
        if (plan.Doors.Length + plan.Windows.Length == 0) return;
        void Place(string id, long typeId, string wall, double at, double sill)
        {
            var host = Get<Wall>(ids[wall]);
            Add(id, () => doc.Create.NewFamilyInstance(Point(walls[wall].At(at), sill), Get<FamilySymbol>(typeId),
                host, level, StructuralType.NonStructural));
            var instance = Get<FamilyInstance>(ids[id]);
            if (sill != 0 || instance.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM) != null)
                Offset(id, instance, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM, sill);
        }
        foreach (var d in plan.Doors)
        {
            Place(d.Id, d.TypeId, d.Wall, d.At, 0);
            ConfigureFrame(d, Get<FamilyInstance>(ids[d.Id]));
        }
        foreach (var w in plan.Windows) Place(w.Id, w.TypeId, w.Wall, w.At, w.Sill);
        doc.Regenerate();
    }

    // Some stock families use a fixed inset from the swing-side face.
    // Only adjust a named, unit-checked instance parameter on a new door.
    // The measured arc, not the name or parameter value, decides success.
    private void ConfigureFrame(PlanDoor door, FamilyInstance instance)
    {
        if (door.Frame == null && door.HingeOffset == null) return;
        Parameter? Named(string name) => instance.GetParameters(name) is { Count: 1 } values ? values[0] : null;
        var masonry = Named("Masonry Frame");
        if (door.Frame != null)
        {
            int value = door.Frame == "masonry" ? 1 : 0;
            if (masonry?.StorageType != StorageType.Integer || masonry.Definition.GetDataType() != SpecTypeId.Boolean.YesNo
                || (masonry.AsInteger() != value && (masonry.IsReadOnly || !masonry.Set(value))))
                throw Error(door.Id, $"Type {door.TypeId} has no usable Masonry Frame switch. Omit frame or choose a compatible family.");
        }
        if (door.HingeOffset is not double offset || door.Frame == "drywall") return;
        var inset = Named("Masonry Inset");
        if (inset is { StorageType: StorageType.Double, IsReadOnly: false }
            && inset.Definition.GetDataType() == SpecTypeId.Length && masonry?.AsInteger() == 1)
        {
            double distance = walls[door.Wall].Thickness / 2 - offset;
            if (Math.Abs(inset.AsDouble() - distance) > 1e-9 && !inset.Set(distance))
                throw Error(door.Id, $"Could not set Masonry Inset for type {door.TypeId}.");
        }
    }

    private static bool Along(string id, XYZ axis, PlanPoint expected)
    {
        double dot = XY(axis.Normalize()).Dot(expected);
        if (!double.IsFinite(dot) || Math.Abs(dot) < Math.Cos(AngleTol))
            throw Error(id, $"Family axis {axis} is not parallel to {expected} within 0.25 degrees.");
        return dot > 0;
    }

    private static void Face(string id, FamilyInstance instance, PlanPoint expected)
    {
        if (Along(id, instance.FacingOrientation, expected)) return;
        if (instance.CanFlipFacing && instance.flipFacing()) return;
        if (instance.CanRotate && instance.rotate()) return;
        throw Error(id, $"Cannot orient type {instance.Symbol.Id.Value} toward {expected}.");
    }

    private void OrientInstances()
    {
        foreach (var d in plan.Doors)
        {
            cancellation.ThrowIfCancellationRequested();
            var instance = Get<FamilyInstance>(ids[d.Id]);
            var host = walls[d.Wall];
            HouseDoorAxes axes;
            bool facingLeft = Along(d.Id, instance.FacingOrientation, host.Normal("left"));
            if (d.IsDouble)
            {
                var pair = ReadDoubleSwing(d, instance);
                if (pair != null) arcsBefore.Add(d.Id);
                else if (d.HingeOffset.HasValue || d.SwingAlongFacing == null)
                {
                    string controls = string.Join(", ", instance.Parameters.Cast<Parameter>()
                        .Where(p => p.Id.Value > 0 && p.StorageType is StorageType.Double or StorageType.Integer)
                        .Select(p => $"{p.Definition.Name}={p.AsValueString() ?? "unset"}").Take(10));
                    throw Error(d.Id, $"No usable double-leaf swing arcs for {instance.Symbol.FamilyName} on a {host.Thickness * 304.8:0.##} mm wall. " +
                        $"Check that this is an equal-leaf double door family and visible in plan. Instance parameters: {controls}.");
                }
                axes = HouseDoorAxes.ResolveDouble(d, pair, facingLeft);
            }
            else
            {
                var arc = ReadSwing(d, instance);
                if (arc != null) arcsBefore.Add(d.Id);
                else if (d.HingeOffset.HasValue || d.HingeAlongHand == null || d.SwingAlongFacing == null)
                {
                    string controls = string.Join(", ", instance.Parameters.Cast<Parameter>()
                        .Where(p => p.Id.Value > 0 && p.StorageType is StorageType.Double or StorageType.Integer)
                        .Select(p => $"{p.Definition.Name}={p.AsValueString() ?? "unset"}").Take(10));
                    throw Error(d.Id, $"No usable swing arc for {instance.Symbol.FamilyName} on a {host.Thickness * 304.8:0.##} mm wall. " +
                        $"Check the frame, host thickness and plan visibility. Instance parameters: {controls}.");
                }
                axes = HouseDoorAxes.Resolve(d, arc, Along(d.Id, instance.HandOrientation, host.Direction()), facingLeft);
            }
            var key = (d.TypeId, d.IsDouble);
            if (calibration.TryGetValue(key, out var previous) && previous != axes)
                throw Error(d.Id, $"Inconsistent hinge or swing calibration for type {d.TypeId}.");
            calibration[key] = axes;
        }
        foreach (var d in plan.Doors)
            Face(d.Id, Get<FamilyInstance>(ids[d.Id]), calibration[(d.TypeId, d.IsDouble)].WantedFacing(d, walls[d.Wall]));
        foreach (var w in plan.Windows) Face(w.Id, Get<FamilyInstance>(ids[w.Id]), walls[w.Wall].Normal(w.Facing));
        foreach (var f in plan.Fixtures.Where(f => f.Representation == "family"))
            OrientFixture(f, Get<FamilyInstance>(ids[f.Id]));
        if (plan.Doors.Length + plan.Windows.Length + plan.Fixtures.Length == 0) return;
        doc.Regenerate();
        // A 180 degree facing correction can also reverse the hand.
        bool changed = false;
        foreach (var d in plan.Doors)
        {
            if (d.IsDouble) continue;
            var instance = Get<FamilyInstance>(ids[d.Id]);
            bool wantEnd = calibration[(d.TypeId, false)].WantHandTowardEnd(d);
            if (Along(d.Id, instance.HandOrientation, walls[d.Wall].Direction()) == wantEnd) continue;
            if (!instance.CanFlipHand || !instance.flipHand())
                throw Error(d.Id, $"Type {d.TypeId} cannot put the hinge toward the wall {d.Hinge}.");
            changed = true;
        }
        if (changed) doc.Regenerate();
    }

    private List<HouseSwing> CollectSwings(PlanDoor door, FamilyInstance instance, double leafWidth)
    {
        var matches = new List<HouseSwing>();
        if (planView == null) return matches;
        using var options = new Options { View = planView };
        using var geometry = instance.get_Geometry(options);
        if (geometry == null) return matches;
        void Visit(GeometryElement g)
        {
            foreach (GeometryObject item in g)
            {
                if (item is GeometryInstance nested)
                {
                    using var children = nested.GetInstanceGeometry();
                    if (children != null) Visit(children);
                }
                if (item is not Arc { IsBound: true } arc || Math.Abs(arc.Normal.Z) < Math.Cos(AngleTol)) continue;
                var match = HouseSwing.InspectLeaf(door, walls[door.Wall], leafWidth, XY(arc.Center), XY(arc.GetEndPoint(0)),
                    XY(arc.Evaluate(0.5, true)), XY(arc.GetEndPoint(1)), arc.Radius, arc.Length / arc.Radius);
                if (match == null) continue;
                if (matches.Any(m => (m.Pivot - match.Pivot).Length() <= Tol && (m.Midpoint - match.Midpoint).Length() <= Tol))
                    continue;
                matches.Add(match);
            }
        }
        Visit(geometry);
        return matches;
    }

    private HouseSwing? ReadSwing(PlanDoor door, FamilyInstance instance)
    {
        var matches = CollectSwings(door, instance, door.Width);
        if (matches.Count > 1)
            throw Error(door.Id, $"Multiple swing arcs for type {door.TypeId}. Use a single-leaf door.");
        if (matches.Count == 1) return matches[0];
        var halves = CollectSwings(door, instance, door.Width / 2);
        if (halves.Count == 2 && halves.Any(a => a.Hinge == "start") && halves.Any(a => a.Hinge == "end"))
            throw Error(door.Id, $"Type {door.TypeId} has double-leaf swing arcs. Set hinge to 'both' for a double door or choose a single-leaf family.");
        return null;
    }

    private HouseDoubleSwing? ReadDoubleSwing(PlanDoor door, FamilyInstance instance)
    {
        var matches = CollectSwings(door, instance, door.Width / 2);
        if (matches.Count == 0)
        {
            var fullSwings = CollectSwings(door, instance, door.Width);
            if (fullSwings.Count > 0)
                throw Error(door.Id, $"Type {door.TypeId} has a single-leaf full-width swing arc. Set hinge to 'start' or 'end', or choose a double-leaf family.");
            return null;
        }
        var starts = matches.Where(m => m.Hinge == "start").ToArray();
        var ends = matches.Where(m => m.Hinge == "end").ToArray();
        if (starts.Length > 1 || ends.Length > 1)
            throw Error(door.Id, $"Multiple swing arcs at the same jamb for double door type {door.TypeId}.");
        if (starts.Length != 1 || ends.Length != 1)
            throw Error(door.Id, $"Incomplete double-door swing arcs for type {door.TypeId}. Expected matching start and end leaves.");
        if (starts[0].Swing != ends[0].Swing)
            throw Error(door.Id, $"Double-door leaves for type {door.TypeId} swing to opposite sides.");
        if (Math.Abs(starts[0].Radius - ends[0].Radius) > Math.Max(Tol, door.LeafWidth * 0.05))
            throw Error(door.Id, $"Double-door leaves for type {door.TypeId} have unequal swing radii ({starts[0].Radius:F3} ft vs {ends[0].Radius:F3} ft).");
        return new(starts[0], ends[0]);
    }

    private XYZ Insertion(string id, FamilyInstance instance, long typeId, XYZ expected)
    {
        if (instance.GetTypeId().Value != typeId || instance.Location is not LocationPoint location)
            throw Error(id, $"Expected type {typeId} with a point location.");
        Close(id, "insertion displacement", location.Point.DistanceTo(expected), 0);
        return location.Point;
    }

    private object Opening(string id, FamilyInstance instance, string wall, long typeId, double at, double sill,
        double width, double height, bool door)
    {
        if (instance.Host?.Id.Value != ids[wall] || instance.LevelId != level.Id)
            throw Error(id, $"The opening is not hosted by wall {wall} on level {level.Id.Value}.");
        var host = walls[wall];
        var point = Insertion(id, instance, typeId, Point(host.At(at), sill));
        var size = Size(id, typeId, door, width, height);
        if (instance.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM) != null)
            Close(id, "sill", Length(instance, BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM), sill);
        return new
        {
            type_id = instance.GetTypeId().Value, host_id = instance.Host.Id.Value, point_ft = Coordinates(point),
            at_ft = (XY(point) - host.Start).Dot(host.Direction()), sill_ft = point.Z - z,
            nominal_width_ft = size.Width, nominal_height_ft = size.Height,
            cut = WallOpening.Require(instance, id),
            hand_axis = Coordinates(instance.HandOrientation), facing_axis = Coordinates(instance.FacingOrientation)
        };
    }

    private object MeasureDoor(PlanDoor d)
    {
        var instance = Get<FamilyInstance>(ids[d.Id]);
        var host = walls[d.Wall];
        var mapping = calibration[(d.TypeId, d.IsDouble)];
        string swing = mapping.Swing(Along(d.Id, instance.FacingOrientation, host.Normal("left")));
        object FormatArc(HouseSwing arc, string leaf) => new
        {
            leaf,
            view_id = planView!.Id.Value, pivot_ft = new[] { arc.Pivot.X, arc.Pivot.Y },
            closed_ft = new[] { arc.Closed.X, arc.Closed.Y },
            hinge_offset_ft = (arc.Pivot - host.At(d.At)).Dot(host.Normal(swing)),
            hinge_error_mm = (arc.Pivot - d.Pivot(host, leaf)).Length() * 304.8,
            open_error_mm = (arc.Open - d.Open(host, leaf)).Length() * 304.8,
            open_ft = new[] { arc.Open.X, arc.Open.Y }, radius_ft = arc.Radius, sweep_degrees = arc.Sweep * 180 / Math.PI
        };

        if (d.IsDouble)
        {
            var pair = ReadDoubleSwing(d, instance);
            if (swing != d.Swing || (pair != null && pair.Swing != swing))
                throw Error(d.Id, $"Final double-door axes or arcs disagree with swing {d.Swing}.");
            if (pair == null)
            {
                if (d.HingeOffset.HasValue) throw Error(d.Id, "Cannot verify the requested hinge offset without visible arcs.");
                if (arcsBefore.Contains(d.Id)) throw Error(d.Id, "The visible swing arcs disappeared after placement.");
                warnings.Add($"Double door type {d.TypeId} uses supplied calibration. Check the visible swings in plan.");
            }
            else if (d.HingeOffset.HasValue)
            {
                foreach (var (leaf, arc) in new[] { ("start", pair.Start), ("end", pair.End) })
                {
                    Close(d.Id, $"{leaf} hinge displacement", (arc.Pivot - d.Pivot(host, leaf)).Length(), 0);
                    Close(d.Id, $"{leaf} open leaf displacement", (arc.Open - d.Open(host, leaf)).Length(), 0);
                    Close(d.Id, $"{leaf} closed leaf displacement", (arc.Closed - d.Closed(host, leaf)).Length(), 0);
                    if (Math.Abs(arc.Sweep - Math.PI / 2) > AngleTol)
                        throw Error(d.Id, $"The measured {leaf} swing is not 90 degrees.");
                }
            }
            else if ((pair.Start.Pivot - d.Pivot(host, "start")).Length() > Tol || (pair.Start.Open - d.Open(host, "start")).Length() > Tol
                || (pair.End.Pivot - d.Pivot(host, "end")).Length() > Tol || (pair.End.Open - d.Open(host, "end")).Length() > Tol)
                warnings.Add($"{d.Id} uses the family inset. Inspect the measured arcs against the drawing. Specify hinge_offset to require an exact pivot.");
            if (d.Frame != null && instance.GetParameters("Masonry Frame").Single().AsInteger() != (d.Frame == "masonry" ? 1 : 0))
                throw Error(d.Id, "The frame changed during regeneration.");
            return new
            {
                opening = Opening(d.Id, instance, d.Wall, d.TypeId, d.At, 0, d.Width, d.Height, true),
                hinge = "both", swing, frame = d.Frame, swing_along_facing = mapping.SwingAlongFacing,
                evidence = pair == null ? "calibrated_axes" : "plan_double_arc_and_axes",
                arcs = pair == null ? null : new[] { FormatArc(pair.Start, "start"), FormatArc(pair.End, "end") }
            };
        }

        string hinge = mapping.Hinge(Along(d.Id, instance.HandOrientation, host.Direction()));
        var single = ReadSwing(d, instance);
        if (hinge != d.Hinge || swing != d.Swing || (single != null && (single.Hinge != hinge || single.Swing != swing)))
            throw Error(d.Id, $"Final door axes or arc disagree with hinge {d.Hinge}, swing {d.Swing}.");
        if (single == null)
        {
            if (d.HingeOffset.HasValue) throw Error(d.Id, "Cannot verify the requested hinge offset without a visible arc.");
            if (arcsBefore.Contains(d.Id)) throw Error(d.Id, "The visible swing arc disappeared after placement.");
            warnings.Add($"Door type {d.TypeId} uses supplied calibration. Check the visible swing in plan.");
        }
        else if (d.HingeOffset.HasValue)
        {
            Close(d.Id, "hinge displacement", (single.Pivot - d.Pivot(host)).Length(), 0);
            Close(d.Id, "open leaf displacement", (single.Open - d.Open(host)).Length(), 0);
            Close(d.Id, "closed leaf displacement", (single.Closed - d.Closed(host)).Length(), 0);
            if (Math.Abs(single.Sweep - Math.PI / 2) > AngleTol)
                throw Error(d.Id, "The measured swing is not 90 degrees.");
        }
        else if ((single.Pivot - d.Pivot(host)).Length() > Tol || (single.Open - d.Open(host)).Length() > Tol)
            warnings.Add($"{d.Id} uses the family inset. Inspect the measured arc against the drawing. Specify hinge_offset to require an exact pivot.");
        if (d.Frame != null && instance.GetParameters("Masonry Frame").Single().AsInteger() != (d.Frame == "masonry" ? 1 : 0))
            throw Error(d.Id, "The frame changed during regeneration.");
        return new
        {
            opening = Opening(d.Id, instance, d.Wall, d.TypeId, d.At, 0, d.Width, d.Height, true),
            hinge, swing, frame = d.Frame, hinge_along_hand = mapping.HingeAlongHand, swing_along_facing = mapping.SwingAlongFacing,
            evidence = single == null ? "calibrated_axes" : "plan_arc_and_axes",
            arc = single == null ? null : new
            {
                view_id = planView!.Id.Value, pivot_ft = new[] { single.Pivot.X, single.Pivot.Y },
                closed_ft = new[] { single.Closed.X, single.Closed.Y },
                hinge_offset_ft = (single.Pivot - host.At(d.At)).Dot(host.Normal(swing)),
                hinge_error_mm = (single.Pivot - d.Pivot(host)).Length() * 304.8,
                open_error_mm = (single.Open - d.Open(host)).Length() * 304.8,
                open_ft = new[] { single.Open.X, single.Open.Y }, radius_ft = single.Radius, sweep_degrees = single.Sweep * 180 / Math.PI
            }
        };
    }

    private object MeasureWindow(PlanWindow w)
    {
        var instance = Get<FamilyInstance>(ids[w.Id]);
        if (!Along(w.Id, instance.FacingOrientation, walls[w.Wall].Normal(w.Facing)))
            throw Error(w.Id, $"The final facing axis is not on the {w.Facing} of {w.Wall}.");
        return new
        {
            opening = Opening(w.Id, instance, w.Wall, w.TypeId, w.At, w.Sill, w.Width, w.Height, false),
            facing = w.Facing
        };
    }
}
