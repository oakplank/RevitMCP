using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private sealed record MarkBox(long Id, PaperBox Box, string Kind, XYZ? Head = null);

    // Measure in view axes after applying the actual scale. Dimension bounds alone
    // would mark the whole space between witness lines as obstructed.
    private static object CheckLabels(View view, JsonElement args, CancellationToken token)
    {
        if (view.Scale <= 0 || view is View3D or ViewSchedule)
            throw new ArgumentException("Use a two-dimensional drawing view.");
        double scale = PaperMm / view.Scale;
        double gap = args.TryGetProperty("gap_mm", out var space) ? space.GetDouble() : 1.5;
        double max = args.TryGetProperty("max_shift_mm", out var shift) ? shift.GetDouble() : 15;
        using var collector = new FilteredElementCollector(view.Document, view.Id);
        var items = collector.OwnedByView(view.Id).WhereElementIsNotElementType()
            .Where(e => e is IndependentTag or RoomTag or TextNote or Dimension).Take(5001).OrderBy(e => e.Id.Value).ToArray();
        if (items.Length > 5000) throw new ArgumentException("Use a view with at most 5000 annotations.");
        double X(XYZ p) => p.DotProduct(view.RightDirection) * scale;
        double Y(XYZ p) => p.DotProduct(view.UpDirection) * scale;
        var labels = new List<MarkBox>();
        var rules = new List<MarkBox>();
        var skipped = new List<long>();
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            using var bounds = item.get_BoundingBox(view);
            long id = item.Id.Value;
            if (bounds == null) { skipped.Add(id); continue; }
            var pts = (from x in new[] { bounds.Min.X, bounds.Max.X } from y in new[] { bounds.Min.Y, bounds.Max.Y }
                       from z in new[] { bounds.Min.Z, bounds.Max.Z } select bounds.Transform.OfPoint(new XYZ(x,y,z))).ToArray();
            var b = new PaperBox(pts.Min(X), pts.Min(Y), pts.Max(X), pts.Max(Y));
            if (item is not Dimension d)
            {
                var head = item is IndependentTag { HasLeader: false, IsOrphaned: false } tag && !item.Pinned
                    ? tag.TagHeadPosition : null;
                labels.Add(new(id, b, AnnotationKind(item)!, head));
                continue;
            }
            if (d.DimensionType.StyleType != DimensionStyleType.Linear || d.Curve is not Line line)
            { skipped.Add(id); continue; }
            bool horizontal = Math.Abs(line.Direction.DotProduct(view.RightDirection)) > .99999;
            if (!horizontal && Math.Abs(line.Direction.DotProduct(view.UpDirection)) < .99999)
            { skipped.Add(id); continue; }

            void Span(XYZ? center, double? length)
            {
                if (center == null || length is not > 0) { skipped.Add(id); return; }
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
            else foreach (DimensionSegment seg in d.Segments) Span(seg.Origin, seg.Value);
            if (rules.Count > 15000) throw new ArgumentException("Too many dimension segments in this drawing.");
        }
        var all = labels.Concat(rules).OrderBy(p => p.Box.Left).ToArray();
        var suggestions = new List<MarkBox>();
        var rows = new List<object>();
        foreach (var label in labels)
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
            if (hits.Length == 0) continue;
            double[]? point = null;
            if (label.Head is { } head && hits.Length <= 32)
            {
                var offsets = new List<(double X, double Y)>();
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
                foreach (var (x,y) in offsets.Distinct().OrderBy(v => Math.Abs(v.X) + Math.Abs(v.Y)))
                {
                    if (Math.Abs(x) + Math.Abs(y) > max) break;
                    var dest = box.Shift(x, y);
                    if (nearby.Any(n => dest.Clashes(n.Box, gap)) || suggestions.Any(n => dest.Clashes(n.Box, gap))) continue;
                    point = Point(head + (x * view.RightDirection + y * view.UpDirection) / scale);
                    suggestions.Add(label with { Box = dest });
                    break;
                }
            }
            rows.Add(new
            {
                annotation_id = label.Id, kind = label.Kind,
                conflicts = hits.Select(h => new { id = h.Id, kind = h.Kind }).Distinct().Take(20).ToArray(),
                suggested_point_ft = point
            });
        }
        var report = Page(args, "conflicts", rows, r => r);
        report["view_id"] = view.Id.Value;
        report["labels_checked"] = labels.Count;
        report["skipped_ids"] = skipped.Distinct().Take(100).ToArray();
        report["skipped_count"] = skipped.Distinct().Count();
        report["note"] = "Approximate printed bounds. Witness lengths and leader boxes can overstate clashes. Verify geometry, text fit and crop in the image.";
        return report;
    }
}
