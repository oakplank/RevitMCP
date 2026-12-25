namespace RevitMCP.Addin;

// Pure, dependency-free projection helpers kept free of Autodesk.Revit types.
internal readonly record struct NormBox(double Left, double Top, double Right, double Bottom)
{
    private const double Epsilon = 1e-9;
    internal double Width => Right - Left;
    internal double Height => Bottom - Top;
    internal double Area => Math.Max(0, Width) * Math.Max(0, Height);
    internal (double X, double Y) Center => ((Left + Right) / 2, (Top + Bottom) / 2);

    internal bool Contains(double x, double y) =>
        x >= Left - Epsilon && x <= Right + Epsilon && y >= Top - Epsilon && y <= Bottom + Epsilon;

    internal bool Intersects(NormBox other) =>
        other.Left <= Right + Epsilon && other.Right >= Left - Epsilon &&
        other.Top <= Bottom + Epsilon && other.Bottom >= Top - Epsilon;

    internal NormBox Clamp01() => new(
        Math.Clamp(Left, 0, 1), Math.Clamp(Top, 0, 1),
        Math.Clamp(Right, 0, 1), Math.Clamp(Bottom, 0, 1));

    internal int[] ToPixelBox(int width, int height)
    {
        if (width <= 0 || height <= 0) return [0, 0, 0, 0];
        var box = Clamp01();
        int left = (int)Math.Floor(box.Left * width);
        int top = (int)Math.Floor(box.Top * height);
        int right = (int)Math.Ceiling(box.Right * width);
        int bottom = (int)Math.Ceiling(box.Bottom * height);
        return [left, top, Math.Max(left, right), Math.Max(top, bottom)];
    }
}

// One visible element projected into image space. Depth is measured in the
// Revit view frame where +Z points toward the viewer, so larger is in front.
internal readonly record struct ProjectedBox(long ElementId, NormBox Box, double Depth, bool Opaque);

internal static class ViewProjection
{
    private const double RangeEpsilon = 1e-9;
    private const double DepthEpsilon = 1e-6;

    // Image Y grows downward while the view frame Y grows upward. Returns null
    // only when the box is completely outside the [0, 1] image rectangle.
    internal static NormBox? ProjectBox(double minX, double maxX, double minY, double maxY,
        double frameMinX, double frameMaxX, double frameMinY, double frameMaxY)
    {
        double width = frameMaxX - frameMinX;
        double height = frameMaxY - frameMinY;
        if (!(width > 0) || !(height > 0)) return null;
        if (double.IsNaN(minX) || double.IsNaN(maxX) || double.IsNaN(minY) || double.IsNaN(maxY) ||
            double.IsInfinity(minX) || double.IsInfinity(maxX) || double.IsInfinity(minY) || double.IsInfinity(maxY))
            return null;
        if (minX > maxX) (minX, maxX) = (maxX, minX);
        if (minY > maxY) (minY, maxY) = (maxY, minY);
        double left = (minX - frameMinX) / width;
        double right = (maxX - frameMinX) / width;
        double top = (frameMaxY - maxY) / height;
        double bottom = (frameMaxY - minY) / height;
        if (right < 0 || left > 1 || bottom < 0 || top > 1) return null;
        return new NormBox(left, top, right, bottom);
    }

    // Matches capture_revit_view (ZoomFitType.FitToPage with
    // FitDirectionType.Horizontal): pixelSize is the image width, and the
    // height follows the frame aspect ratio.
    internal static (int Width, int Height) ImageDimensions(double frameWidth, double frameHeight, int pixelSize)
    {
        if (pixelSize < 1) throw new ArgumentOutOfRangeException(nameof(pixelSize), "Pixel size must be positive.");
        if (!(frameWidth > 0) || !(frameHeight > 0) ||
            double.IsInfinity(frameWidth) || double.IsInfinity(frameHeight))
            return (pixelSize, pixelSize);
        int width = pixelSize;
        int height = (int)Math.Round(pixelSize * frameHeight / frameWidth, MidpointRounding.AwayFromZero);
        return (width, Math.Max(1, height));
    }

    internal static bool MatchesRegion(NormBox box, NormBox? region, (double X, double Y)? point)
    {
        if (region.HasValue && point.HasValue)
            throw new ArgumentException("Use either region_norm or point_norm, not both.");
        if (region is { } area) return box.Intersects(area);
        if (point is { } p) return box.Contains(p.X, p.Y);
        return true;
    }

    // Classifies an element's model Z span against a plan view range. The
    // zones mirror Revit's top clip, cut, bottom clip and view
    // depth planes.
    internal static string ClassifyViewRange(double elemMinZ, double elemMaxZ, double cutZ,
        double bottomZ, double topZ, double depthZ, bool lookingUp = false)
    {
        if (elemMinZ > elemMaxZ) (elemMinZ, elemMaxZ) = (elemMaxZ, elemMinZ);
        if (elemMinZ <= cutZ + RangeEpsilon && elemMaxZ >= cutZ - RangeEpsilon) return "cut";
        if (lookingUp)
        {
            if (elemMaxZ < cutZ - RangeEpsilon)
                return elemMaxZ >= bottomZ - RangeEpsilon ? "below_cut_above_bottom" : "below_cut";
            if (elemMinZ <= topZ + RangeEpsilon) return "above_cut_below_top";
            return elemMinZ <= depthZ + RangeEpsilon ? "view_depth" : "above_depth";
        }
        if (elemMaxZ < cutZ - RangeEpsilon)
        {
            if (elemMaxZ >= bottomZ - RangeEpsilon) return "below_cut_above_bottom";
            if (elemMaxZ >= depthZ - RangeEpsilon) return "view_depth";
            return "below_depth";
        }
        if (elemMinZ <= topZ + RangeEpsilon) return "above_cut_below_top";
        return "above_top";
    }

    // Depth and projected boxes are estimates. A wall across the middle of a
    // target can cover its centre while leaving most of the target in view.
    internal readonly record struct Overlap(long Id, double Depth, NormBox Bounds, double Fraction);
    internal sealed record Occlusion(Overlap[] Hits, int Total, int Measured, double Fraction);
    internal static Occlusion Estimate2DOcclusion(IReadOnlyList<ProjectedBox> elements, long targetId,
        NormBox targetBox, double targetDepth, int maxOccluders = 5, long? hostId = null, long? parentId = null,
        CancellationToken token = default)
    {
        if (maxOccluders <= 0 || targetBox.Area <= 0) return new([], 0, 0, 0);
        var matches = new List<Overlap>();
        for (int i = 0; i < elements.Count; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            var candidate = elements[i];
            if (!candidate.Opaque || candidate.ElementId == targetId || candidate.Depth <= targetDepth + DepthEpsilon ||
                candidate.ElementId == hostId || candidate.ElementId == parentId) continue;
            var b = candidate.Box;
            var clip = new NormBox(Math.Max(b.Left, targetBox.Left), Math.Max(b.Top, targetBox.Top),
                Math.Min(b.Right, targetBox.Right), Math.Min(b.Bottom, targetBox.Bottom));
            if (clip.Area > 0) matches.Add(new(candidate.ElementId, candidate.Depth, clip, clip.Area / targetBox.Area));
        }

        // The display limit must never change the verdict. Bound the union
        // work on dense views and report when the fraction is a lower bound.
        var largest = matches.OrderByDescending(m => m.Fraction).ThenByDescending(m => m.Depth)
            .ThenBy(m => m.Id).Take(64).ToArray();
        var hits = largest.Take(maxOccluders).OrderByDescending(m => m.Depth).ThenBy(m => m.Id).ToArray();
        double fraction = largest.Length == 0 ? 0 : largest[0].Fraction == 1 ? 1 :
            Math.Min(1, UnionArea(largest) / targetBox.Area);
        return new(hits, matches.Count, largest.Length, fraction);
    }

    // Sweep vertical strips and merge Y intervals so overlapping boxes count once.
    private static double UnionArea(Overlap[] overlaps)
    {
        var boxes = overlaps.Select(m => m.Bounds).OrderBy(b => b.Top).ToArray();
        var edges = boxes.SelectMany(b => new[] { b.Left, b.Right }).Distinct().Order().ToArray();
        double area = 0;
        for (int i = 1; i < edges.Length; i++)
        {
            double bottom = double.NegativeInfinity, height = 0;
            foreach (var b in boxes)
            {
                if (b.Right <= edges[i - 1] || b.Left >= edges[i]) continue;
                height += Math.Max(0, b.Bottom - Math.Max(bottom, b.Top));
                bottom = Math.Max(bottom, b.Bottom);
            }
            area += (edges[i] - edges[i - 1]) * height;
        }
        return area;
    }
}
