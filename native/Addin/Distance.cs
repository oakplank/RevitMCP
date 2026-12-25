using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Positions are feet along a finite line in the host model, even for linked geometry.
    private readonly record struct Interval(double From, double To);
    private const double GapTolerance = 1e-7; // feet

    private static object MeasureDistance(BimSession session, JsonElement args, CancellationToken token)
    {
        var link = args.TryGetProperty("link_instance_id", out _)
            ? Required<RevitLinkInstance>(session.Document, args, "link_instance_id") : null;
        var doc = link == null ? session.Document : LoadedLink(link);
        using var transform = link?.GetTransform() ?? Transform.Identity;
        string unit = Text(args, "length_unit") ?? "ft";
        double scale = UnitUtils.ConvertFromInternalUnits(1, DisplayUnit(unit));
        double Output(double feet) => Math.Round(feet * scale, 9);
        bool stored = args.TryGetProperty("result_handle", out var key);
        var ids = stored ? session.ResolveSet(key, token, 256)
            : Ids(args, link == null ? "element_ids" : "linked_element_ids").Select(id => new ElementId(id)).ToArray();
        if (stored && ids.Length == 0) throw new ArgumentException("The stored set is empty.");
        if (ids.Distinct().Count() != ids.Length) throw new ArgumentException("Duplicate element ID.");
        var elements = ids.Select(id => doc.GetElement(id) ??
            throw new ArgumentException($"Element {id.Value} was not found in the specified document.")).ToArray();
        bool walls = args.TryGetProperty("elevation_ft", out var elevation);
        double station = args.TryGetProperty("station", out var fraction) ? fraction.GetDouble() : 0.5;
        double axis = 0;
        XYZ start, end;
        if (walls) (start, end, axis) = WallProbe(elements, transform, elevation.GetDouble(), station);
        else (start, end) = (Vector(args.GetProperty("start_ft")), Vector(args.GetProperty("end_ft")));
        if (!XYZ.IsWithinLengthLimits(start) || !XYZ.IsWithinLengthLimits(end))
            throw new ArgumentException("Points must be within Revit design limits.");
        var delta = end - start;
        double length = delta.GetLength();
        var result = new Dictionary<string, object?>
        {
            ["status"] = "success", ["length_unit"] = unit, ["measured"] = true
        };
        if (!walls)
        {
            result["distance"] = Output(length);
            result["horizontal"] = Output(Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y));
            result["vertical"] = Output(delta.Z);
            if (ids.Length == 0) return result;
        }
        if (length <= doc.Application.ShortCurveTolerance)
            throw new ArgumentException("Use a longer line to intersect solids.");
        var direction = delta.Normalize();
        if (link != null) result["link_instance_id"] = link.Id.Value;
        result["checked_count"] = ids.Length;
        if (stored) result["result_handle"] = key;
        else if (walls) result[link == null ? "element_ids" : "linked_element_ids"] = ids.Select(id => id.Value);
        var spans = CutSolids(elements, transform, start, end, direction, token, out var unavailable, out int parts);
        if (parts > 0) result["included_part_count"] = parts;
        result["crossed_count"] = spans.Select(s => s.Id).Distinct().Count();
        result["unavailable"] = unavailable;
        if (walls)
        {
            result["axis_distance"] = Output(axis);
            result["station"] = station;
            result["elevation_ft"] = start.Z;
            result["scope"] = "Only the two wall solids at this cut. Other obstructions are excluded.";
            if (unavailable.Count > 0 || spans.Count != 2 || spans[0].Id == spans[1].Id)
            {
                result["measured"] = false;
                result["distance"] = null;
                result["probe_start_ft"] = Point(start);
                result["probe_end_ft"] = Point(end);
                result["reason"] = unavailable.Count > 0 ? "geometry_unavailable"
                    : spans.Select(s => s.Id).Distinct().Count() < 2 ? "no_wall_at_cut" : "multiple_wall_spans";
                result["span_counts"] = ids.Select(id => spans.Count(s => s.Id == id.Value));
                return result;
            }
            double from = spans[0].Span.To, to = spans[1].Span.From;
            result["distance"] = to - from <= GapTolerance ? 0 : Output(to - from);
            result["start_ft"] = Point(start + direction * from);
            result["end_ft"] = Point(start + direction * to);
            double overlap = Math.Min(from, spans[1].Span.To) - Math.Max(to, spans[0].Span.From);
            if (overlap > GapTolerance) result["overlap"] = Output(overlap);
            return result;
        }

        result["scope"] = "Offsets from start_ft for the selected solids and included parts. Only bounded gaps lie between solids. Coincident faces count as contact.";
        result["spans"] = spans.OrderBy(s => s.Span.From).Select(s => new
        {
            id = s.Id, from = Output(s.Span.From), to = Output(s.Span.To)
        });
        result["complete"] = unavailable.Count == 0;
        if (unavailable.Count > 0)
            result["note"] = "No gaps reported. Some elements lack usable solid geometry. For curtain walls, use get_element_relationships and select the panels and mullions.";
        if (unavailable.Count == 0)
        {
            var gaps = new List<object>();
            double previous = 0;
            void Gap(double to)
            {
                if (to - previous > GapTolerance) gaps.Add(new
                {
                    from = Output(previous), to = Output(to), length = Output(to - previous),
                    bounded = previous > 0 && to < length
                });
            }
            foreach (var interval in MergeIntervals(spans.Select(s => s.Span)))
            {
                Gap(interval.From);
                previous = interval.To;
            }
            Gap(length);
            result["gaps"] = gaps;
        }
        return result;
    }

    private static IEnumerable<ElementId> MeasurementParts(Element element)
    {
        if (element is FamilyInstance family)
            foreach (var part in family.GetSubComponentIds()) yield return part;
        if (element is Autodesk.Revit.DB.Architecture.Railing rail)
        {
            if (rail.TopRail is { } top && top != ElementId.InvalidElementId) yield return top;
            foreach (var part in rail.GetHandRails()) yield return part;
        }
        var category = element.Category?.BuiltInCategory;
        bool duct = category is BuiltInCategory.OST_DuctCurves or BuiltInCategory.OST_DuctFitting or BuiltInCategory.OST_DuctAccessory;
        if (duct || category is BuiltInCategory.OST_PipeCurves or BuiltInCategory.OST_PipeFitting or BuiltInCategory.OST_PipeAccessory)
            foreach (var id in InsulationLiningBase.GetInsulationIds(element.Document, element.Id)) yield return id;
        if (duct)
            foreach (var id in InsulationLiningBase.GetLiningIds(element.Document, element.Id)) yield return id;
    }

    private static List<(long Id, Interval Span)> CutSolids(Element[] elements, Transform transform,
        XYZ start, XYZ end, XYZ direction, CancellationToken token, out List<long> unavailable, out int parts)
    {
        unavailable = [];
        var spans = new List<(long Id, Interval Span)>();
        double length = start.DistanceTo(end);
        using var local = transform.Inverse;
        var localStart = local.OfPoint(start);
        var localDirection = local.OfVector(direction);
        using var options = new Options { DetailLevel = ViewDetailLevel.Fine };
        using var settings = new SolidCurveIntersectionOptions();
        int work = 0;
        var seen = elements.Select(e => e.Id.Value).ToHashSet();
        var queue = new Queue<Element>(elements);
        while (queue.TryDequeue(out var element))
        {
            token.ThrowIfCancellationRequested();
            var portions = new List<Interval>();
            bool supported = element is not (RevitLinkInstance or ElementType);
            int solids = 0;
            void Collect(GeometryElement? geometry, Transform placement, int depth)
            {
                if (geometry == null || depth > 12) { supported = false; return; }
                using var inverse = placement.Inverse;
                using var line = Line.CreateBound(inverse.OfPoint(start), inverse.OfPoint(end));
                foreach (var item in geometry)
                {
                    token.ThrowIfCancellationRequested();
                    if (++work > 16384) throw new InvalidOperationException($"Geometry limit reached on {element.Id.Value}. Narrow the measurement set.");
                    if (item is GeometryInstance instance)
                    {
                        using var nested = instance.GetSymbolGeometry();
                        using var combined = placement.Multiply(instance.Transform);
                        Collect(nested, combined, depth + 1);
                    }
                    else if (item is Mesh) supported = false;
                    else if (item is Solid solid && solid.Faces.Size > 0)
                    {
                        solids++;
                        using var cut = solid.IntersectWithCurve(line, settings);
                        for (int i = 0; i < cut.SegmentCount; i++)
                        {
                            using var part = cut.GetCurveSegment(i);
                            double At(int n) => Math.Clamp((placement.OfPoint(part.GetEndPoint(n)) - start).DotProduct(direction), 0, length);
                            double a = At(0), b = At(1);
                            portions.Add(new(Math.Min(a, b), Math.Max(a, b)));
                            if (portions.Count > 2048) throw new InvalidOperationException($"Too many intersections on element {element.Id.Value}.");
                        }
                    }
                }
            }
            if (supported)
            {
                try
                {
                    // Shared components are separate Revit elements and can project beyond the parent's bounds.
                    foreach (var partId in MeasurementParts(element))
                    {
                        if (!seen.Add(partId.Value)) continue;
                        if (seen.Count > 1024) throw new InvalidOperationException($"Part limit reached on {element.Id.Value}. Narrow the set.");
                        if (element.Document.GetElement(partId) is { } child) queue.Enqueue(child);
                        else unavailable.Add(partId.Value);
                    }
                    // A miss against the model bounds is conclusive. A hit still needs the solid.
                    using var box = element.get_BoundingBox(null);
                    double enter = 0, exit = length;
                    if (box is { Enabled: true } && !ClipRay(localStart, localDirection, BoxPlanes(box, 1e-6), ref enter, ref exit))
                        continue;
                    if (element is Wall { CurtainGrid: not null })
                    {
                        unavailable.Add(element.Id.Value);
                        continue;
                    }
                    using var geometry = element.get_Geometry(options);
                    Collect(geometry, transform, 0);
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException) { supported = false; }
            }
            if (!supported || solids == 0) unavailable.Add(element.Id.Value);
            else foreach (var span in MergeIntervals(portions)) spans.Add((element.Id.Value, span));
            if (spans.Count > 2048) throw new InvalidOperationException("Too many intersections. Narrow the measurement set.");
        }
        parts = seen.Count - elements.Length;
        return spans;
    }

    private static IEnumerable<Interval> MergeIntervals(IEnumerable<Interval> spans)
    {
        Interval? last = null;
        foreach (var span in spans.OrderBy(s => s.From))
        {
            if (last is Interval prior)
            {
                if (span.From <= prior.To + GapTolerance) { last = new(prior.From, Math.Max(prior.To, span.To)); continue; }
                yield return prior;
            }
            last = span;
        }
        if (last.HasValue) yield return last.Value;
    }

    private static (XYZ Start, XYZ End, double Axis) WallProbe(Element[] pair, Transform placement, double elevation, double station)
    {
        (XYZ Start, XYZ End, double Reach) Axis(Element e)
        {
            if (e is not Wall wall || wall.WallType.Kind != WallKind.Basic ||
                wall.CrossSection != WallCrossSection.Vertical || wall.Location is not LocationCurve { Curve: Line line })
                throw new ArgumentException("Use two straight, vertical basic walls or specify a line with start_ft and end_ft.");
            XYZ At(int i)
            {
                var p = placement.OfPoint(line.GetEndPoint(i));
                return new XYZ(p.X, p.Y, elevation);
            }
            return (At(0), At(1), wall.Width + 0.25);
        }
        if (!placement.BasisZ.IsAlmostEqualTo(XYZ.BasisZ))
            throw new ArgumentException("Use an explicit line for a tilted link.");
        var a = Axis(pair[0]);
        var b = Axis(pair[1]);
        var d = (a.End - a.Start).Normalize();
        if (d.CrossProduct(b.End - b.Start).GetLength() > GapTolerance)
            throw new ArgumentException("Walls must be parallel. Supply an explicit line for other angles.");
        double x = (b.Start - a.Start).DotProduct(d), y = (b.End - a.Start).DotProduct(d);
        double lo = Math.Max(0, Math.Min(x, y)), hi = Math.Min(a.Start.DistanceTo(a.End), Math.Max(x, y));
        var separation = b.Start - a.Start - d * x;
        if (hi <= lo || separation.GetLength() < GapTolerance)
            throw new ArgumentException("Use distinct parallel wall axes with an overlapping run.");
        var origin = a.Start + d * (lo + station * (hi - lo));
        var normal = separation.Normalize();
        return (origin - normal * a.Reach, origin + separation + normal * b.Reach, separation.GetLength());
    }
}
