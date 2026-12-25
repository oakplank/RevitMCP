using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private sealed record MarkBox(long Id, PaperBox Box, string Kind, XYZ? Head = null, ElementId? LeaderType = null,
        (double X, double Y)? Aim = null);

    private static PaperBox LabelBounds(View view, BoundingBoxXYZ bounds)
    {
        var scale = PaperMm / view.Scale;
        var right = view.RightDirection;
        var up = view.UpDirection;
        using var transform = bounds.Transform;
        var pts = BoxPoints(bounds).Select(transform.OfPoint).ToArray();
        double X(XYZ p) => p.DotProduct(right) * scale;
        double Y(XYZ p) => p.DotProduct(up) * scale;
        return new(pts.Min(X), pts.Min(Y), pts.Max(X), pts.Max(Y));
    }

    // Measure in view axes after applying the actual scale. Dimension bounds alone
    // would mark the whole space between witness lines as obstructed.
    private static Dictionary<string, object?> CheckLabels(Autodesk.Revit.UI.UIApplication app, View view,
        JsonElement args, CancellationToken token, Dictionary<long, TagGuide>? anchors = null,
        Dictionary<long, XYZ>? proposals = null)
    {
        if (view.Scale <= 0 || view is View3D or ViewSchedule)
            throw new ArgumentException("Use a two-dimensional drawing view.");
        double scale = PaperMm / view.Scale;
        double gap = args.TryGetProperty("gap_mm", out var space) ? space.GetDouble() : 1.5;
        double max = args.TryGetProperty("max_shift_mm", out var shift) ? shift.GetDouble() : 15;
        using var collector = new FilteredElementCollector(view.Document, view.Id);
        var items = DrawingItems(collector, view).WhereElementIsNotElementType()
            .Where(e => e is IndependentTag or SpatialElementTag or TextNote or Dimension).Take(5001).OrderBy(e => e.Id.Value).ToArray();
        if (items.Length > 5000) throw new ArgumentException("Use a view with at most 5000 annotations.");
        double X(XYZ p) => p.DotProduct(view.RightDirection) * scale;
        double Y(XYZ p) => p.DotProduct(view.UpDirection) * scale;
        var labels = new List<MarkBox>();
        var rules = new List<MarkBox>();
        var skipped = new HashSet<long>();
        var skippedBoxes = new List<(long Id, PaperBox Box)>();
        var requested = Ids(args, "annotation_ids").ToHashSet();
        bool checkInk = Flag(args, "check_linework");
        int spans = 0, unmeasuredText = 0;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            using var bounds = item.get_BoundingBox(view);
            long id = item.Id.Value;
            if (bounds == null) { skipped.Add(id); continue; }
            var b = LabelBounds(view, bounds);
            if (item is not Dimension d)
            {
                var tag = item as IndependentTag;
                var movable = tag is { IsOrphaned: false, Pinned: false };
                bool withLeader = movable && checkInk && tag!.HasLeader;
                var refs = withLeader && requested.Contains(id) ? tag!.GetTaggedReferences() : null;
                bool measureHead = refs?.Count == 1;
                var head = movable && (!tag!.HasLeader || withLeader && (!requested.Contains(id) || measureHead)) ? tag.TagHeadPosition : null;
                XYZ? aim = measureHead ? LeaderAim(tag!, refs![0]) : null;
                labels.Add(new(id, b, AnnotationKind(item)!, head, withLeader ? tag!.GetTypeId() : null,
                    aim == null ? null : (X(aim), Y(aim))));
                continue;
            }
            if (d.DimensionType.StyleType != DimensionStyleType.Linear || d.Curve is not Line line)
            { skipped.Add(id); skippedBoxes.Add((id, b)); continue; }
            bool horizontal = Math.Abs(line.Direction.DotProduct(view.RightDirection)) > .99999;
            if (!horizontal && Math.Abs(line.Direction.DotProduct(view.UpDirection)) < .99999)
            { skipped.Add(id); skippedBoxes.Add((id, b)); continue; }

            double textSize = (d.DimensionType.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? 0) * PaperMm;
            // The drag point locates the middle along the dimension line. The leader end
            // locates one edge and the perpendicular center, even on a displaced segment.
            bool AddText(DimensionSegment? segment)
            {
                if (textSize <= 0) return false;
                try
                {
                    if (!(segment?.IsTextPositionAdjustable() ?? d.IsTextPositionAdjustable())) return false;
                    XYZ? text = segment == null ? d.TextPosition : segment.TextPosition;
                    XYZ? edge = segment == null ? d.LeaderEndPosition : segment.LeaderEndPosition;
                    if (text == null || edge == null) return false;
                    double x = X(horizontal ? text : edge), y = Y(horizontal ? edge : text);
                    double w = horizontal ? Math.Abs(X(edge) - x) : textSize / 2;
                    double h = horizontal ? textSize / 2 : Math.Abs(Y(edge) - y);
                    if (!(w > 0 && h > 0)) return false;
                    rules.Add(new(id, new PaperBox(x - w, y - h, x + w, y + h), "dimension_text"));
                    return true;
                }
                catch (Exception e) when (RecoverableReadError(e)) { return false; }
            }

            void Span(XYZ? center, double? length, DimensionSegment? segment = null)
            {
                if (center == null || length is not > 0) { skipped.Add(id); return; }
                if (++spans > 5000) throw new ArgumentException("Too many dimension segments in this drawing.");
                if (!AddText(segment)) unmeasuredText++;
                var a = center - line.Direction * (length.Value / 2);
                var z = center + line.Direction * (length.Value / 2);
                foreach (var p in new[] { a, z })
                {
                    var witness = horizontal ? new PaperBox(X(p) - .15, b.Bottom, X(p) + .15, b.Top)
                        : new PaperBox(b.Left, Y(p) - .15, b.Right, Y(p) + .15);
                    rules.Add(new(id, witness, horizontal ? "vertical_witness" : "horizontal_witness"));
                }
                var baseline = horizontal ? new PaperBox(b.Left, Y(center) - .2, b.Right, Y(center) + .2)
                    : new PaperBox(X(center) - .2, b.Bottom, X(center) + .2, b.Top);
                rules.Add(new(id, baseline, "dimension"));
            }
            if (d.NumberOfSegments == 0) Span(d.Origin, d.Value);
            else foreach (DimensionSegment seg in d.Segments) Span(seg.Origin, seg.Value, seg);
        }
        var all = labels.Concat(rules).OrderBy(p => p.Box.Left).ToArray();
        var targets = labels.Where(l => requested.Contains(l.Id)).ToArray();
        if (targets.Length != requested.Count)
            throw new ArgumentException("These IDs are not visible tags or notes with bounds in this view: " +
                string.Join(", ", requested.Except(targets.Select(t => t.Id)).Take(12)));
        var unmeasured = new HashSet<long>();
        var outsideCrop = new List<long>();
        int regions = 0;
        double resolution = double.PositiveInfinity;
        IEnumerable<(MarkBox Label, DrawingInk? Ink)> Inspect()
        {
            if (!checkInk)
            {
                foreach (var label in requested.Count > 0 ? targets : labels.AsEnumerable()) yield return (label, null);
                yield break;
            }
            double margin = max + gap + 1;
            foreach (var group in LineworkAreas(targets, margin))
            {
                token.ThrowIfCancellationRequested();
                var neighbours = labels.Where(t => t.LeaderType != null && t.Head != null &&
                    !group.Any(g => g.Id == t.Id) && group.Any(g => t.Box.Clashes(g.Box, margin))).Take(64);
                var measured = group.Concat(neighbours).ToArray();
                var detail = RenderLinework(app, view, group, measured, margin, unmeasured, token);
                if (measured.Any(t => t.LeaderType != null))
                {
                    var heads = measured.ToDictionary(t => t.Id);
                    all = all.Select(t => heads.GetValueOrDefault(t.Id, t)).OrderBy(t => t.Box.Left).ToArray();
                }
                regions++;
                resolution = Math.Min(resolution, detail.Resolution);
                foreach (var tag in measured.Take(group.Length))
                {
                    if (proposals == null && !detail.WithinCrop(tag.Box))
                    {
                        outsideCrop.Add(tag.Id);
                        unmeasured.Add(tag.Id);
                    }
                    if (!unmeasured.Contains(tag.Id)) yield return (tag, detail);
                }
            }
        }
        var walls = checkInk && (anchors != null || targets.Any(t => t.Aim != null))
            ? PlanWallEdges(view, token) : [];
        var leaderReview = new List<object>();
        var edgeContacts = new List<object>();
        var suggestions = new List<MarkBox>();
        var rows = new List<object>();
        foreach (var (label, ink) in Inspect())
        {
            token.ThrowIfCancellationRequested();
            var box = label.Box;
            var nearby = new List<MarkBox>();
            foreach (var mark in all)
            {
                if (mark.Box.Left > box.Right + max + gap) break;
                if (mark.Id != label.Id && mark.Box.Clashes(box, max + gap)) nearby.Add(mark);
            }
            var hits = nearby.Where(m => m.Box.Clashes(box, gap)).ToArray();
            // The corners of an oval or diamond tag are empty. Keep light
            // contacts available for review without suggesting a needless move.
            bool touches = ink?.Crosses(box) == true;
            double depth = touches ? ink!.Depth(box) : 0;
            bool crosses = touches && depth >= .35 * Math.Min(box.Width, box.Height) / 2;
            if (touches && !crosses) edgeContacts.Add(new { annotation_id = label.Id, depth_mm = Math.Round(depth, 1) });
            var guide = anchors?[label.Id];
            var aim = guide is { } anchor ? (anchor.X, anchor.Y) : label.Aim;
            double reach = guide?.MaxShift ?? max;
            var barriers = aim is { } origin ? walls.Where(w => w.Wall != guide?.HostWall &&
                w.Near(origin.X, origin.Y, reach + Math.Max(Math.Abs(box.X - origin.X), Math.Abs(box.Y - origin.Y)))).ToArray() : [];
            int CrossedWalls(PaperBox dest) => aim is not { } start ? 0 :
                barriers.Count(w => w.Crosses(start.X, start.Y, dest));
            if (ink != null && label.Aim is { } start)
            {
                int lines = ink.Crossings(box, start.X, start.Y);
                int axes = CrossedWalls(box);
                if (lines > 0 || axes > 0)
                    leaderReview.Add(new { annotation_id = label.Id, estimated_crossings = lines, wall_axes_crossed = axes });
            }
            // A new tag must fit with a paper gap. Existing drawings only
            // flag deep crossings and retain slight contacts for review.
            if (guide != null)
            {
                guide.Issue = !guide.Near(box) ? "outside_target" :
                    guide.Ambiguous(box) ? "ambiguous_target" :
                    CrossedWalls(box) > 0 && !OpenPath(view, guide, box, barriers, token) ? "across_wall" :
                    hits.Length > 0 ? "annotation_overlap" :
                    !ink!.Clear(box, gap) ? "linework_or_gap" : null;
                if (guide.Issue == null) continue;
            }
            else if (hits.Length == 0 && !crosses) continue;
            double[]? point = null, movement = null;
            int? leaderCrossings = null;
            int choiceWalls = 0;
            if (label.Head is { } head && hits.Length <= 32 && (anchors == null || proposals != null))
            {
                var offsets = new List<(double X, double Y)>();
                // Re-exporting after a move can shift raster edges a pixel.
                // Keep a small search margin. The final check uses the requested gap.
                double inkGap = guide != null ? gap + 2 / ink!.Resolution : gap;
                string blocked = "outside_target";
                foreach (var conflict in hits)
                {
                    var b = conflict.Box;
                    if (conflict.Kind != "horizontal_witness")
                    {
                        offsets.Add((b.Left - gap - box.Right, 0));
                        offsets.Add((b.Right + gap - box.Left, 0));
                    }
                    if (conflict.Kind != "vertical_witness")
                    {
                        offsets.Add((0, b.Top + gap - box.Bottom));
                        offsets.Add((0, b.Bottom - gap - box.Top));
                    }
                }
                if (ink != null)
                {
                    // A tight gap can be narrower than the coarse search grid.
                    foreach (var (x, y) in offsets.ToArray())
                        for (int k = 1; k <= 5; k++)
                            offsets.Add((x + Math.Sign(x) * k / 10d, y + Math.Sign(y) * k / 10d));
                    // Search nearest first. Bound work even for large maximum shifts.
                    var step = Math.Max(.5, max / 40);
                    int n = (int)(max / step);
                    for (int i = -n; i <= n; i++)
                        for (int j = -n; j <= n; j++)
                            if ((i * i + j * j) * step * step <= max * max)
                                offsets.Add((i * step, j * step));
                }
                // Prefer a short clear path back to the host or leader.
                // Without an anchor, keep the smallest axis-aligned move.
                double best = double.PositiveInfinity;
                int fewestWalls = int.MaxValue;
                var paths = new List<(double X, double Y, double Cost)>();
                (double X, double Y)? choice = null;
                foreach (var (x,y) in offsets.Distinct().OrderBy(v => Math.Abs(v.X) + Math.Abs(v.Y)))
                {
                    if (x * x + y * y > reach * reach) continue;
                    var dest = box.Shift(x, y);
                    if (guide is { } host && !host.Near(dest)) continue;
                    if (guide != null && guide.Ambiguous(dest))
                    {
                        if (blocked == "outside_target") blocked = "ambiguous_target";
                        continue;
                    }
                    if (ink != null && !ink.Clear(dest, inkGap))
                    {
                        if (blocked is "outside_target" or "ambiguous_target") blocked = "linework_or_gap";
                        continue;
                    }
                    if (nearby.Any(n => dest.Clashes(n.Box, gap)) || suggestions.Any(n => dest.Clashes(n.Box, gap)))
                    {
                        if (blocked != "across_wall") blocked = "annotation_overlap";
                        continue;
                    }
                    if (ink == null || aim is not { } target)
                    {
                        choice = (x, y);
                        break;
                    }
                    double dx = dest.X - target.X, dy = dest.Y - target.Y;
                    double length = Math.Sqrt(dx * dx + dy * dy);
                    double cost = length + .2 * Math.Sqrt(x * x + y * y);
                    int axes = CrossedWalls(dest);
                    bool testOpening = axes > 0 && guide?.Opening != null;
                    if (guide != null && axes > 0)
                    {
                        blocked = "across_wall";
                        if (!testOpening) continue;
                    }
                    if (!testOpening && (axes > fewestWalls || axes == fewestWalls && cost >= best)) continue;
                    int crossings = ink.Crossings(dest, target.X, target.Y);
                    cost += crossings * Math.Max(box.Height, 3);
                    if (testOpening)
                    {
                        if (cost < best) paths.Add((x, y, cost));
                        continue;
                    }
                    if (axes == fewestWalls && cost >= best) continue;
                    fewestWalls = axes;
                    best = cost;
                    choice = (x, y);
                    leaderCrossings = crossings;
                    choiceWalls = axes;
                }
                // Rank on paper first. Limit expensive geometry checks per tag.
                foreach (var path in paths.OrderBy(p => p.Cost).Take(12))
                {
                    if (path.Cost >= best) break;
                    if (!OpenPath(view, guide!, box.Shift(path.X, path.Y), barriers, token)) continue;
                    choice = (path.X, path.Y);
                    break;
                }
                if (choice == null && guide != null) guide.BlockedBy = blocked;
                if (choice is { } move)
                {
                    var next = head + (move.X * view.RightDirection + move.Y * view.UpDirection) / scale;
                    proposals?.Add(label.Id, next);
                    point = Point(next);
                    movement = [Math.Round(move.X, 2), Math.Round(move.Y, 2)];
                    suggestions.Add(label with { Box = box.Shift(move.X, move.Y) });
                }
            }
            var row = new Dictionary<string, object?>
            {
                ["annotation_id"] = label.Id, ["kind"] = label.Kind,
                ["conflicts"] = hits.Select(h => new { id = (long?)h.Id, kind = h.Kind }).Distinct().Take(crosses ? 19 : 20)
                    .Concat(crosses ? [new { id = (long?)null, kind = "drawing_linework" }] : []).ToArray(),
                ["suggested_point_ft"] = point
            };
            if (movement != null) row["shift_mm"] = movement;
            if (leaderCrossings != null)
            {
                row["estimated_leader_crossings"] = leaderCrossings;
                if (choiceWalls > 0) row["suggested_wall_axes_crossed"] = choiceWalls;
            }
            if (crosses) row["linework_depth_mm"] = Math.Round(depth, 1);
            rows.Add(row);
        }
        var report = Page(args, "conflicts", rows, r => r);
        report["view_id"] = view.Id.Value;
        report["labels_checked"] = requested.Count > 0 ? requested.Count - unmeasured.Count : labels.Count;
        skipped.UnionWith(unmeasured);
        report["skipped_ids"] = skipped.Take(100).ToArray();
        report["skipped_count"] = skipped.Count;
        if (checkInk)
        {
            var linework = new Dictionary<string, object> { ["pixels_per_mm"] = Math.Round(resolution, 2) };
            if (regions > 1) linework["regions"] = regions;
            if (unmeasured.Count > 0)
            {
                report["complete"] = false;
                linework["unmeasured_ids"] = unmeasured.Order().ToArray();
                if (outsideCrop.Count > 0) linework["outside_model_crop_ids"] = outsideCrop;
                linework["warning"] = "Some heads could not be checked. Check the crop, stacked tags and full view before moving tags.";
            }
            var unknown = targets.Where(t => t.LeaderType != null && t.Aim == null).Select(t => t.Id).ToArray();
            if (unknown.Length > 0) linework["unmeasured_leader_ids"] = unknown;
            if (edgeContacts.Count > 0) linework["edge_contacts"] = edgeContacts;
            if (leaderReview.Count > 0) linework["leaders_to_review"] = leaderReview;
            if (targets.Any(t => t.LeaderType != null))
                linework["leader_note"] = "Check leaders with capture=detail. Crossing estimates use a straight line to an elbow, free end or insertion point.";
            var near = skippedBoxes.Where(s => targets.Any(t => s.Box.Clashes(t.Box, max + gap)))
                .Select(s => s.Id).Distinct().Take(100).ToArray();
            if (near.Length > 0) linework["nearby_skipped_ids"] = near;
            static bool Axis(XYZ v) => Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z))) > .99999;
            if (!Axis(view.RightDirection) || !Axis(view.UpDirection))
                linework["rotated_view"] = "Bounds in this view can overstate the printed size.";
            report["linework"] = linework;
        }
        if (unmeasuredText > 0) report["unmeasured_dimension_texts"] = unmeasuredText;
        report["note"] = "Estimated bounds. Check text, host and clearance in the preview image.";
        return report;
    }
}
