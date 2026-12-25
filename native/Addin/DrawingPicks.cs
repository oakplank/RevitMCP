using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private readonly record struct ImageHit(Element Element, NormBox Box, double Z, double Miss,
        (int Layer, double Depth, double Distance) Rank, bool Insert = false)
    {
        internal long Id { get; } = Element.Id.Value;
    }

    // Depth resolves the front facade in elevations. A grid or an entire
    // linked document can have nearer bounds than anything in the drawing.
    // Keep these candidates, but rank individual model elements first.
    private static (int, double, double) DrawingRank(Element element, View view, double z, double distance)
    {
        if (element is RevitLinkInstance || DiagramElement(element)) return (3, 0, distance);
        if (element is DatumPlane or CurtainGridLine) return (2, 0, distance);
        if (view is ViewSection)
        {
            if (element.ViewSpecific) return (0, 0, distance);
            if (view.ViewType is ViewType.Elevation or ViewType.Section) return (1, -z, distance);
        }
        return (1, 0, distance);
    }

    // Wall axes pass directly through openings. Give an insert at the pick
    // the rank of its own wall if the wall would otherwise come first.
    private static void OrderOpenings(List<ImageHit> hits, View view, Transform projection, XYZ point, double pixel)
    {
        if (hits.Count < 2) return;
        var walls = hits.Where(h => h.Element is Wall && h.Miss == 0).ToDictionary(h => h.Element.Id, h => h.Rank);
        if (walls.Count == 0) return;
        for (int i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            if (hit.Miss > 0 || hit.Element is not FamilyInstance instance ||
                instance.Category?.BuiltInCategory is not (BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows)
                || instance.Host is not Wall host) continue;
            // A joined wall can be the only visible wall at a host opening.
            // The plan insertion point is still the family's own reference.
            if (view is ViewPlan && instance.Location is LocationPoint location)
            {
                var origin = projection.OfPoint(location.Point);
                if (Math.Abs(origin.X - point.X) <= pixel / 2 && Math.Abs(origin.Y - point.Y) <= pixel / 2)
                {
                    hits[i] = hit with { Rank = (1, 0, 0), Insert = true };
                    continue;
                }
            }
            if (walls.TryGetValue(host.Id, out var rank) && rank.CompareTo(hit.Rank) <= 0)
                hits[i] = hit with { Rank = rank, Insert = true };
        }
    }

    // An elevation can show a railing through its slab edge's bounding box.
    // Rank actual solids along the view normal before falling back to depth.
    // The result is still a list of candidates. Symbolic lines, cut patterns
    // and detail components don't necessarily follow solid geometry.
    private static void RefineSectionPick(List<ImageHit> hits, BoundingBoxXYZ crop,
        Transform axes, Transform? placement, XYZ point, CancellationToken token)
    {
        if (hits.Count < 2 || hits[0].Rank.Layer != 1) return;
        var candidates = hits.Where(h => h.Rank.Layer == 1 && h.Miss == 0).Take(24).ToArray();
        if (candidates.Length < 2) return;
        try
        {
            using var local = axes.Inverse;
            using var basis = crop.Transform;
            double front = axes.OfPoint(basis.OfPoint(crop.Max)).Z;
            double back = axes.OfPoint(basis.OfPoint(crop.Min)).Z;
            if (!(front > back)) return;
            var start = local.OfPoint(new XYZ(point.X, point.Y, front));
            var end = local.OfPoint(new XYZ(point.X, point.Y, back));
            if (!XYZ.IsWithinLengthLimits(start) || !XYZ.IsWithinLengthLimits(end)) return;
            var solids = CutSolids(candidates.Select(h => h.Element).ToArray(), placement ?? Transform.Identity,
                start, end, (end - start).Normalize(), token, out var unknown, out _);
            // A curtain wall is a container. Its panel geometry is collected separately.
            if (solids.Count == 0 || unknown.Contains(hits[0].Id) && hits[0].Element is not Wall { CurtainGrid: not null }) return;
            var first = solids.MinBy(s => s.Span.From);
            int nearest = hits.FindIndex(h => h.Id == first.Id);
            if (nearest <= 0) return;
            var best = hits[nearest];
            hits.RemoveAt(nearest);
            hits.Insert(0, best);
        }
        catch (Exception ex) when (RecoverableReadError(ex)) { } // Keep the projected order.
    }

    // Use the same plane as draw_detail_lines. A sheet point in the gap or
    // overlap between split regions cannot give one reliable model point.
    private static double[]? DrawingPoint(View view, Transform axes, XYZ pick, DrawingPart[]? split)
    {
        try
        {
            if (split != null)
            {
                XYZ? source = null;
                foreach (var part in split)
                {
                    double x = pick.X - part.Dx, y = pick.Y - part.Dy;
                    if (x < part.Bounds.Left || x > part.Bounds.Right ||
                        y < part.Bounds.Bottom || y > part.Bounds.Top) continue;
                    if (source != null) return null;
                    source = new XYZ(x, y, 0);
                }
                if (source == null) return null;
                pick = source;
            }
            using var local = axes.Inverse;
            return Point(InView(view, local.OfPoint(pick)));
        }
        catch (Exception ex) when (RecoverableReadError(ex)) { return null; }
    }

    // A rotated beam's box can cover most of the next bay. Rank 2D
    // candidates by distance to the tag head or projected axis. For symbols
    // without an axis use the long centerline of the box and its thickness.
    // This changes the order only. Bounds alone cannot prove visibility.
    private static double PickDistanceSquared(Element element, Transform projection, double x, double y,
        double left, double right, double bottom, double top, int viewScale)
    {
        double centerX = (left + right) / 2, centerY = (bottom + top) / 2;
        double radius = Math.Min(right - left, top - bottom) / 2;
        double reach = ((right - left) - (top - bottom)) / 2;
        if (reach > 0) centerX = Math.Clamp(x, centerX - reach, centerX + reach);
        if (reach < 0) centerY = Math.Clamp(y, centerY + reach, centerY - reach);
        try
        {
            if (element is IndependentTag tag)
            {
                var head = projection.OfPoint(tag.TagHeadPosition);
                centerX = head.X; centerY = head.Y; radius = 0;
            }
            else if (element is TextNote note)
            {
                var head = projection.OfPoint(note.Coord);
                var along = projection.OfVector(note.BaseDirection * note.Width * viewScale);
                var up = projection.OfVector(note.UpDirection * note.Height * viewScale);
                double start = note.HorizontalAlignment switch
                {
                    HorizontalTextAlignment.Center => -.5, HorizontalTextAlignment.Right => -1, _ => 0
                };
                double span = along.X * along.X + along.Y * along.Y;
                if (span > 0)
                {
                    var a = head - up / 2;
                    double t = Math.Clamp(((x - a.X) * along.X + (y - a.Y) * along.Y) / span, start, start + 1);
                    centerX = a.X + t * along.X;
                    centerY = a.Y + t * along.Y;
                    radius = 0;
                }
            }
            else if (element.Location is LocationCurve { Curve: Line { IsBound: true } line })
            {
                var a = projection.OfPoint(line.GetEndPoint(0));
                var b = projection.OfPoint(line.GetEndPoint(1));
                double dx = b.X - a.X, dy = b.Y - a.Y, span = dx * dx + dy * dy;
                double t = span > 0 ? Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / span, 0, 1) : 0;
                centerX = a.X + t * dx; centerY = a.Y + t * dy;
                // A wide pier and a thin bar can share a drafting axis. Keep
                // the bar's thickness when the box aligns with a straight axis.
                if (element is not FamilyInstance { ViewSpecific: true } ||
                    Math.Min(Math.Abs(dx), Math.Abs(dy)) > 1e-7) radius = 0;
            }
        }
        catch (Exception ex) when (RecoverableReadError(ex)) { } // Fall back to the box.
        return (centerX - x) * (centerX - x) + (centerY - y) * (centerY - y) + radius * radius;
    }
}
