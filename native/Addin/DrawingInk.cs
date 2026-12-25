using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // A whole wall's bounding box cannot tell whether a door opening is clear.
    // Render a local detail once, then query any rectangle in constant time.
    private sealed class DrawingInk
    {
        private readonly PaperBox frame;
        private readonly int[,] sums;
        private readonly double dx, dy;
        private readonly PaperBox? original;
        internal double Resolution => Math.Min(dx, dy);

        internal DrawingInk(PaperBox frame, PaperBox? original, byte[] png, CancellationToken token)
        {
            this.frame = frame;
            this.original = original;
            using var stream = new MemoryStream(png);
            var image = new FormatConvertedBitmap(BitmapFrame.Create(stream,
                BitmapCreateOptions.None, BitmapCacheOption.OnDemand), PixelFormats.Bgr32, null, 0);
            int w = image.PixelWidth, h = image.PixelHeight;
            dx = w / frame.Width;
            dy = h / frame.Height;
            if (Resolution < 6 || Math.Abs(dx - dy) > .02 * Resolution || w * (long)h > 5_000_000)
                throw new InvalidOperationException("Could not align the detail image to the drawing. Check fewer, closer tags.");
            var pixels = new byte[w * h * 4];
            image.CopyPixels(pixels, w * 4, 0);
            sums = new int[h + 1, w + 1];
            for (int y = 0; y < h; y++)
            {
                token.ThrowIfCancellationRequested();
                int run = 0;
                for (int x = 0; x < w; x++)
                {
                    int p = (y * w + x) * 4;
                    // Count contrast edges and solid black fills. Uniform grey
                    // surfaces alone are not evidence of crossing lines.
                    if ((pixels[p] < 24 && pixels[p + 1] < 24 && pixels[p + 2] < 24) || (x > 0 && Edge(p, p - 4)) || (y > 0 && Edge(p, p - w * 4))) run++;
                    sums[y + 1, x + 1] = sums[y, x + 1] + run;
                }
            }

            bool Edge(int a, int b) => Math.Abs(pixels[a] - pixels[b]) >= 40 ||
                Math.Abs(pixels[a + 1] - pixels[b + 1]) >= 40 || Math.Abs(pixels[a + 2] - pixels[b + 2]) >= 40;
        }

        internal bool WithinCrop(PaperBox box) => original == null || original.Value.Contains(box);

        internal bool Crosses(PaperBox box)
        {
            if (!frame.Contains(box))
                throw new InvalidOperationException("The detail image does not cover the requested tag. Check the crop.");
            if (original is PaperBox crop)
            {
                box = new PaperBox(Math.Max(box.Left, crop.Left), Math.Max(box.Bottom, crop.Bottom),
                    Math.Min(box.Right, crop.Right), Math.Min(box.Top, crop.Top));
                if (box.Width <= 0 || box.Height <= 0) return false;
            }
            int x0 = Math.Clamp((int)Math.Floor((box.Left - frame.Left) * dx), 0, sums.GetLength(1) - 1);
            int x1 = Math.Clamp((int)Math.Ceiling((box.Right - frame.Left) * dx), 0, sums.GetLength(1) - 1);
            int y0 = Math.Clamp((int)Math.Floor((frame.Top - box.Top) * dy), 0, sums.GetLength(0) - 1);
            int y1 = Math.Clamp((int)Math.Ceiling((frame.Top - box.Bottom) * dy), 0, sums.GetLength(0) - 1);
            return sums[y1, x1] - sums[y1, x0] - sums[y0, x1] + sums[y0, x0] >= 2;
        }

        // Use nested rectangles to distinguish a mark near the border from a
        // line through the middle. This measures the box, not the glyphs.
        internal double Depth(PaperBox tag)
        {
            double low = 0, high = Math.Min(tag.Width, tag.Height) / 2;
            while (high - low > .05)
            {
                double mid = (low + high) / 2;
                var inner = new PaperBox(tag.Left + mid, tag.Bottom + mid, tag.Right - mid, tag.Top - mid);
                if (Crosses(inner)) low = mid;
                else high = mid;
            }
            return low;
        }

        // Rank clear heads by the ink along a straight leader. Attached
        // leaders end near a symbol, so omit the symbol itself at the tip.
        internal int Crossings(PaperBox tag, double x, double y)
        {
            double vx = tag.X - x, vy = tag.Y - y;
            double distance = Math.Sqrt(vx * vx + vy * vy);
            bool dark = false;
            int count = 0;
            double step = Math.Max(.2, distance / 256);
            for (double d = 1.5; d < distance; d += step)
            {
                double a = x + d * vx / distance, b = y + d * vy / distance;
                var sample = new PaperBox(a - .12, b - .12, a + .12, b + .12);
                if (tag.Clashes(sample, 0)) break;
                if (!frame.Contains(sample)) continue;
                bool hit = Crosses(sample);
                if (hit && !dark) ++count;
                dark = hit;
            }
            return count;
        }

        internal bool Clear(PaperBox tag, double gap)
        {
            var area = new PaperBox(tag.Left - gap, tag.Bottom - gap, tag.Right + gap, tag.Top + gap);
            return WithinCrop(tag) && frame.Contains(area) && !Crosses(area);
        }
    }

    // For an attached leader Revit exposes no end. Only estimate one for
    // a point-based family. Never change the leader to obtain a position.
    private static XYZ? LeaderAim(IndependentTag tag, Reference target)
    {
        try
        {
            if (tag.HasLeaderElbow(target)) return tag.GetLeaderElbow(target);
            if (tag.LeaderEndCondition == LeaderEndCondition.Free) return tag.GetLeaderEnd(target);
            var element = tag.Document.GetElement(target.ElementId);
            if (element is RevitLinkInstance link)
            {
                if (link.GetLinkDocument()?.GetElement(target.LinkedElementId) is not FamilyInstance { Location: LocationPoint p }) return null;
                using var transform = link.GetTransform();
                return transform.OfPoint(p.Point);
            }
            return element is FamilyInstance { Location: LocationPoint point } ? point.Point : null;
        }
        catch (Exception e) when (RecoverableReadError(e)) { return null; }
    }

    // Work only on a temporary copy. Revit includes the leader in a tag's
    // bounds. Measure just the heads, then restore every leader before export.
    // Hiding the whole category would make another tag's leader disappear.
    private static void IsolateTagHeads(View copy, MarkBox[] targets, int required, HashSet<long> unmeasured)
    {
        var doc = copy.Document;
        doc.Regenerate();
        using var owned = new FilteredElementCollector(doc, copy.Id);
        var tags = owned.OwnedByView(copy.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>()
            .Where(t => !t.IsOrphaned).ToArray();
        var right = copy.RightDirection;
        var up = copy.UpDirection;
        bool At(XYZ delta) => Math.Abs(delta.DotProduct(right)) <= 1e-6 && Math.Abs(delta.DotProduct(up)) <= 1e-6;
        var selected = new List<(int Index, IndependentTag Copy)>();
        for (int i = 0; i < targets.Length; i++)
        {
            var mark = targets[i];
            var source = doc.GetElement(new ElementId(mark.Id));
            var typeId = source.GetTypeId();
            var matches = tags.Where(t => t.GetTypeId() == typeId && At(t.TagHeadPosition - mark.Head!)).ToArray();
            if (matches.Length > 1)
            {
                var local = TagTargets(source);
                var linked = LinkedTagTargets(source).ToHashSet();
                matches = matches.Where(t => TagTargets(t).SequenceEqual(local) && linked.SetEquals(LinkedTagTargets(t))).ToArray();
            }
            if (matches.Length != 1 || matches[0].HasLeader != (mark.LeaderType != null) ||
                (i < required && !matches[0].CanBeHidden(copy)))
            {
                if (i < required) unmeasured.Add(mark.Id);
                continue;
            }
            if (i >= required && matches[0].GetTaggedReferences().Count != 1) continue;
            selected.Add((i, matches[0]));
        }

        var leaders = selected.Where(t => t.Copy.HasLeader).ToArray();
        if (leaders.Length > 0)
        {
            using var measure = new SubTransaction(doc);
            ScriptEdits.Expect(measure.Start(), TransactionStatus.Started);
            foreach (var (_, tag) in leaders) tag.HasLeader = false;
            doc.Regenerate();
            foreach (var (i, tag) in leaders)
            {
                var mark = targets[i];
                using var bounds = tag.get_BoundingBox(copy);
                if (tag.HasLeader || bounds == null || !At(tag.TagHeadPosition - mark.Head!))
                {
                    if (i < required) unmeasured.Add(mark.Id);
                    continue;
                }
                targets[i] = mark with { Box = LabelBounds(copy, bounds) };
            }
            ScriptEdits.Expect(measure.RollBack(), TransactionStatus.RolledBack);
        }
        var hide = selected.Where(t => t.Index < required && !unmeasured.Contains(targets[t.Index].Id))
            .Select(t => t.Copy.Id).ToList();
        if (hide.Count > 0) copy.HideElements(hide);
    }

    // Keep the print resolution of a local detail even when the requested tags
    // span a whole floor. Separate the most distant clusters, never the drawing.
    private static IEnumerable<MarkBox[]> LineworkAreas(MarkBox[] tags, double margin)
    {
        var bounds = tags.Select(t => t.Box).Aggregate((a, b) => a.Union(b));
        // Render nearby leaders separately so each check sees the others.
        bool nearbyLeader = tags.Any(t => t.LeaderType != null &&
            tags.Any(u => u.Id != t.Id && t.Box.Clashes(u.Box, margin)));
        if (!nearbyLeader && Math.Max(bounds.Width, bounds.Height) + 2 * margin <= 240)
        {
            yield return tags;
            yield break;
        }
        if (tags.Length == 1)
            throw new ArgumentException($"Tag {tags[0].Id}, shift and gap exceed 240 mm on paper. Reduce max_shift_mm or gap_mm.");
        double Coordinate(MarkBox t) => bounds.Width >= bounds.Height ? t.Box.X : t.Box.Y;
        var sorted = tags.OrderBy(Coordinate).ToArray();
        int cut = Enumerable.Range(1, sorted.Length - 1).MaxBy(i => Coordinate(sorted[i]) - Coordinate(sorted[i - 1]));
        foreach (var group in LineworkAreas(sorted[..cut], margin)) yield return group;
        foreach (var group in LineworkAreas(sorted[cut..], margin)) yield return group;
    }

    private static DrawingInk RenderLinework(UIApplication app, View view, MarkBox[] targets, MarkBox[] measured, double margin,
        HashSet<long> unmeasured, CancellationToken token)
    {
        if (view is not (ViewPlan or ViewSection) || targets.Length is 0 or > 8)
            throw new ArgumentException("For check_linework use 1-8 movable independent tags in a plan, section or elevation.");
        var invalid = targets.Where(t => t.Head == null).Select(t => t.Id).ToArray();
        if (invalid.Length > 0)
            throw new ArgumentException($"Linework needs unpinned, hosted independent tags. A tag with a leader must have a single reference. Check IDs {string.Join(", ", invalid)}.");
        using var shape = view.GetCropRegionShapeManager();
        if (view.CropBoxActive && (shape.ShapeSet || shape.NumberOfSplitRegions > 1))
            throw new ArgumentException("Use a single rectangular crop to check model linework.");
        double scale = PaperMm / view.Scale;
        PaperBox? original = view.CropBoxActive ? ViewCrop(view) : null;
        var bounds = targets.Select(t => t.Box).Aggregate((a, b) => a.Union(b));
        var doc = view.Document;
        var points = Bounds(doc, targets.Select(t => t.Id).ToArray(), view);
        var requestedFrame = IncludeTagHosts(view, points, measured.Select(t => t.Id), margin / scale);
        return TemporaryCapture(app.ActiveUIDocument, () =>
        {
            View copy = null!;
            new ScriptEdits().Apply(app, doc, "Inspect drawing linework",
                () =>
                {
                    copy = FocusCopy(doc, view, points, margin / scale, hideAnnotations: false, annotationDetail: []);
                    IsolateTagHeads(copy, measured, targets.Length, unmeasured);
                }, token);

            var page = PrintedOutline(copy, points[0]);
            var frame = requestedFrame ?? ViewCrop(copy, DetailContextMm);
            if (view.Scale != copy.Scale || !copy.RightDirection.IsAlmostEqualTo(view.RightDirection) ||
                !copy.UpDirection.IsAlmostEqualTo(view.UpDirection) || !frame.Contains(bounds))
                throw new InvalidOperationException("Cannot align this detail. Try fewer tags in a smaller view.");
            int pixels = (int)Math.Clamp(Math.Ceiling(12 * Math.Max(frame.Width, frame.Height)), 64, 2048);
            token.ThrowIfCancellationRequested();
            return new DrawingInk(frame, original, RenderRegion(copy, "linework", page, frame, pixels), token);
        });
    }
}
