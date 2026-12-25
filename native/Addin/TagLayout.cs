using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

// The Revit IDs of newly created tags can change on commit. Keep the source
// identities and the reviewed paper positions, never a rolled-back tag object.
internal readonly record struct TagReference(long Value, bool Created = false);
internal sealed record TagPosition(TagReference View, long? Link, TagReference Target, TagReference Type, string? Text,
    double[] Anchor, double[] Initial, double[] Final);

internal sealed record NewTag(ElementId Id, View View, long? Link, long Target, XYZ Anchor, bool ExplicitOffset,
    BuiltInCategory? PointCategory)
{
    internal bool Clear { get; set; }
    internal double Shift { get; set; }
    internal string? Issue { get; set; }
    internal double MaxShift => ExplicitOffset ? 15 : 24;
}

// An unled label beyond a wall corner can be free of ink and still appear
// to describe a different door. Keep its centre aligned with the opening.
internal sealed record TagGuide(double X, double Y, double MaxShift, long? HostWall = null,
    double AlongX = 0, double AlongY = 0, double HalfWidth = 0, XYZ? Opening = null)
{
    internal string? Issue { get; set; }
    internal List<(double X, double Y)> Neighbours { get; } = [];
    internal string? BlockedBy { get; set; }

    // An unled tag can be clear of ink but read as the next door's mark.
    // Check the whole label, not just its centre. The difference of the
    // two squared distances is linear. Its extreme is at the corner facing
    // the other insertion point. Exact ties need a leader too.
    internal bool Ambiguous(PaperBox box)
    {
        foreach (var (x, y) in Neighbours)
        {
            double dx = x - X, dy = y - Y;
            double cx = (dx > 0 ? box.Right : box.Left) - X;
            double cy = (dy > 0 ? box.Top : box.Bottom) - Y;
            if (2 * (cx * dx + cy * dy) >= dx * dx + dy * dy - 1e-6) return true;
        }
        return false;
    }

    internal bool Near(PaperBox box)
    {
        double x = box.X - X, y = box.Y - Y;
        return x * x + y * y <= 24 * 24 && Math.Abs(x * AlongX + y * AlongY) <= HalfWidth;
    }
}

internal static partial class ModelTools
{
    // A clear patch across a partition can put a tag in the wrong room.
    // Test the path on paper. These are visible host wall axes, not solids.
    private readonly record struct WallEdge(long Wall, double X, double Y, double EndX, double EndY)
    {
        internal bool Near(double x, double y, double radius) =>
            Math.Min(X, EndX) <= x + radius && Math.Max(X, EndX) >= x - radius &&
            Math.Min(Y, EndY) <= y + radius && Math.Max(Y, EndY) >= y - radius;

        internal bool Crosses(double x, double y, PaperBox box)
        {
            double dx = box.X - x, dy = box.Y - y, u = EndX - X, v = EndY - Y;
            double det = dx * v - dy * u;
            if (Math.Abs(det) < 1e-9) return false;
            double a = ((X - x) * v - (Y - y) * u) / det;
            double b = ((X - x) * dy - (Y - y) * dx) / det;
            return a > 1e-6 && a <= 1 && b >= 0 && b <= 1;
        }
    }

    private static WallEdge[] PlanWallEdges(View view, CancellationToken token)
    {
        if (view is not ViewPlan) return [];
        var walls = new List<WallEdge>();
        using var visible = new FilteredElementCollector(view.Document, view.Id);
        var right = view.RightDirection;
        var up = view.UpDirection;
        double scale = PaperMm / view.Scale;
        double X(XYZ p) => p.DotProduct(right) * scale;
        double Y(XYZ p) => p.DotProduct(up) * scale;
        foreach (Wall wall in visible.OfClass(typeof(Wall)))
        {
            token.ThrowIfCancellationRequested();
            if (wall.Location is not LocationCurve { Curve: { IsBound: true } axis }) continue;
            var points = axis.Tessellate();
            for (int i = 1; i < points.Count; i++)
            {
                if (walls.Count >= 50_000) throw new ArgumentException("Too many wall segments. Check a smaller plan view.");
                var a = points[i - 1];
                var b = points[i];
                walls.Add(new(wall.Id.Value, X(a), Y(a), X(b), Y(b)));
            }
        }
        return walls.ToArray();
    }

    private static TagGuide LocateTag(NewTag tag)
    {
        var view = tag.View;
        var doc = view.Document;
        var link = tag.Link is long id ? doc.GetElement(new ElementId(id)) as RevitLinkInstance : null;
        var source = tag.Link == null ? doc : link?.GetLinkDocument();
        var element = source?.GetElement(new ElementId(tag.Target)) ??
            throw new InvalidOperationException("The tag target is no longer available.");
        using var transform = link?.GetTransform() ?? Transform.Identity;
        var anchor = transform.OfPoint(TagAnchor(element, view));
        if (anchor.DistanceTo(tag.Anchor) > 1e-6)
            throw new InvalidOperationException("The target moved after tagging. Move it before the tag step.");
        double scale = PaperMm / view.Scale;
        var right = view.RightDirection;
        var up = view.UpDirection;
        double x = anchor.DotProduct(right) * scale, y = anchor.DotProduct(up) * scale;
        if (view is not ViewPlan || element is not FamilyInstance { Host: Wall wall } family ||
            family.Category?.BuiltInCategory is not (BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows))
            return new(x, y, tag.MaxShift);

        var along = wall.Location is LocationCurve { Curve: Line axis } ? axis.Direction : family.HandOrientation;
        var direction = transform.OfVector(along);
        double Size(BuiltInParameter field)
        {
            foreach (var owner in new Element[] { family, family.Symbol })
                if (owner.get_Parameter(field) is { HasValue: true, StorageType: StorageType.Double } p && p.AsDouble() > 0)
                    return p.AsDouble();
            return 0;
        }
        double width = Size(BuiltInParameter.FAMILY_WIDTH_PARAM);
        double height = Size(BuiltInParameter.FAMILY_HEIGHT_PARAM);
        return new(x, y, tag.MaxShift, link == null ? wall.Id.Value : null,
            direction.DotProduct(right), direction.DotProduct(up), width > 0 ? width * scale / 2 : 1.5,
            height > 0 ? anchor + transform.OfVector(XYZ.BasisZ * (height / 2)) : null);
    }

    private static void NearbyTargets(View view, NewTag[] tags, Dictionary<long, TagGuide> guides, CancellationToken token)
    {
        if (view is not ViewPlan) return;
        double scale = PaperMm / view.Scale;
        var right = view.RightDirection;
        var up = view.UpDirection;
        foreach (var group in tags.Where(t => t.PointCategory != null).GroupBy(t => (t.Link, t.PointCategory)))
        {
            var link = group.Key.Link is long id ? view.Document.GetElement(new ElementId(id)) as RevitLinkInstance : null;
            if (link == null && group.Key.Link != null) throw new InvalidOperationException("The tag link is no longer available.");
            using var transform = link?.GetTransform() ?? Transform.Identity;
            using var host = new FilteredElementCollector(view.Document, view.Id);
            using var linked = VisibleLink(host, view, link);
            var source = linked ?? host;
            var targets = group.Select(t =>
            {
                using var bounds = view.Document.GetElement(t.Id).get_BoundingBox(view) ??
                    throw new InvalidOperationException("The new tag has no measurable bounds.");
                var box = LabelBounds(view, bounds);
                // Twice the maximum distance from insertion to any corner.
                double radius = 48 + Math.Sqrt(box.Width * box.Width + box.Height * box.Height);
                return (t.Target, Guide: guides[t.Id.Value], radius);
            }).ToArray();
            foreach (var e in source.OfCategory(group.Key.PointCategory!.Value).WhereElementIsNotElementType())
            {
                token.ThrowIfCancellationRequested();
                if (e is not FamilyInstance { Location: LocationPoint location }) continue;
                var p = transform.OfPoint(location.Point);
                double x = p.DotProduct(right) * scale, y = p.DotProduct(up) * scale;
                foreach (var (own, guide, radius) in targets)
                {
                    if (own == e.Id.Value || Math.Abs(x - guide.X) > radius || Math.Abs(y - guide.Y) > radius) continue;
                    if (guide.Neighbours.Count == 512)
                        throw new ArgumentException("Too many nearby targets for unled tags. Use leaders or a closer view.");
                    guide.Neighbours.Add((x, y));
                }
            }
        }
    }

    // A lining wall often has the same opening as the door's host. Its
    // location line continues across the opening. Check the actual cut at
    // mid-height before rejecting a short path through that line.
    private static bool OpenPath(View view, TagGuide guide, PaperBox dest, WallEdge[] walls, CancellationToken token)
    {
        if (guide.Opening is not { } start) return false;
        var crossed = walls.Where(w => w.Crosses(guide.X, guide.Y, dest)).Select(w => w.Wall).Distinct()
            .Take(17).Select(id => view.Document.GetElement(new ElementId(id))).ToArray();
        if (crossed.Length > 16) return false;
        var vector = ((dest.X - guide.X) * view.RightDirection + (dest.Y - guide.Y) * view.UpDirection) * (view.Scale / PaperMm);
        if (vector.GetLength() < view.Document.Application.ShortCurveTolerance) return false;
        using var identity = Transform.Identity;
        var hits = CutSolids(crossed, identity, start, start + vector, vector.Normalize(), token, out var missing, out _);
        return missing.Count == 0 && hits.Count == 0;
    }

    // Resolve only new tags. A second transaction inside the edit group can
    // measure the regenerated drawing and still leave a single Undo item.
    internal static (TagPosition[] Positions, string? Block) ArrangeNewTags(UIApplication app, NewTag[] tags,
        ScriptEdits edits, TagPosition[]? reviewed, CancellationToken token)
    {
        if (reviewed != null && reviewed.Length != tags.Length)
            throw new InvalidOperationException("The set of tags to arrange changed. Preview again.");
        if (tags.Length == 0) return ([], null);
        var view = tags[0].View;
        if (tags.Length > 8 || tags.Any(t => t.View.Id != view.Id))
            throw new ArgumentException("Use auto_layout for up to eight new tags in a single view per preview.");
        var doc = view.Document;
        var ids = tags.Select(t => t.Id.Value).ToArray();
        if (ids.Distinct().Count() != ids.Length || ids.Except(edits.Created).Any())
            throw new InvalidOperationException("Only tags created by this action can be arranged.");
        var items = tags.Select(t => doc.GetElement(t.Id) is IndependentTag { IsOrphaned: false, HasLeader: false } item
            ? item : throw new ArgumentException("Use auto_layout with hosted independent tags without leaders.")).ToArray();
        var input = JsonSerializer.SerializeToElement(new { annotation_ids = ids, check_linework = true, limit = 8, max_shift_mm = tags.Max(t => t.MaxShift) });
        var anchors = tags.ToDictionary(t => t.Id.Value, LocateTag);
        NearbyTargets(view, tags, anchors, token);
        var proposed = new Dictionary<long, XYZ>();
        bool Check(bool suggest)
        {
            foreach (var guide in anchors.Values) guide.Issue = "unmeasured";
            var report = CheckLabels(app, view, input, token, anchors, suggest ? proposed : null);
            return (int)report["labels_checked"]! == ids.Length && (int)report["total"]! == 0;
        }

        bool clear = reviewed == null && Check(true);
        // As in snapshot verification, a new host, view or symbol is identified
        // by creation order. Existing IDs and IDs inside links must match exactly.
        TagReference Identity(long id)
        {
            int index = Array.BinarySearch(edits.Created, id);
            return index < 0 ? new(id) : new(index, true);
        }
        var positions = new TagPosition[tags.Length];
        var moves = new List<(IndependentTag Item, XYZ Point)>();
        for (int i = 0; i < tags.Length; i++)
        {
            var tag = tags[i];
            var item = items[i];
            var initial = item.TagHeadPosition;
            var position = new TagPosition(Identity(view.Id.Value), tag.Link,
                tag.Link == null ? Identity(tag.Target) : new(tag.Target), Identity(item.GetTypeId().Value),
                SafeTagText(item), Point(tag.Anchor), Point(initial), Point(initial));
            if (reviewed != null)
            {
                var prior = reviewed[i];
                if (prior.View != position.View || prior.Link != position.Link || prior.Target != position.Target ||
                    prior.Type != position.Type || prior.Text != position.Text ||
                    !Same(initial, prior.Initial) || !Same(tag.Anchor, prior.Anchor))
                    throw new InvalidOperationException("The tag target, type, text or position changed. Preview again.");
                position = prior;
            }
            else if (proposed.TryGetValue(tag.Id.Value, out var point))
                position = position with { Final = Point(point) };

            positions[i] = position;
            if (!Same(initial, position.Final))
            {
                var to = AsPoint(position.Final);
                tag.Shift = initial.DistanceTo(to) * PaperMm / view.Scale;
                if (tag.Shift > tag.MaxShift + .001) throw new InvalidOperationException("Tag shift exceeds the paper distance limit.");
                moves.Add((item, to));
            }
        }
        if (moves.Count > 0)
        {
            var adjusted = new ScriptEdits();
            adjusted.Apply(app, doc, "Arrange new tags", () =>
            {
                foreach (var (item, to) in moves) item.TagHeadPosition = to;
            }, token);
            if (adjusted.Created.Length != 0 || adjusted.Deleted.Length != 0 || adjusted.Changed.Except(ids).Any())
                throw new InvalidOperationException("Arranging tags affected other elements.");
            for (int i = 0; i < tags.Length; i++)
                if (!Same(items[i].TagHeadPosition, positions[i].Final))
                    throw new InvalidOperationException("Revit did not retain the proposed tag position.");
        }

        if (moves.Count > 0 || reviewed != null) clear = Check(false);
        foreach (var tag in tags)
        {
            tag.Clear = clear;
            var guide = anchors[tag.Id.Value];
            tag.Issue = guide.Issue != null && guide.BlockedBy != null
                ? "no_clear_position: " + guide.BlockedBy : guide.Issue;
        }
        return (positions, clear ? null : "Check layout_issue. Omit affected targets or place them with leaders without auto_layout.");

        static XYZ AsPoint(double[] point) => new(point[0], point[1], point[2]);
        static bool Same(XYZ a, double[] b) => a.DistanceTo(AsPoint(b)) < 1e-6;
    }
}
