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
    // six returned zones mirror Revit's top clip, cut, bottom clip and view
    // depth planes.
    internal static string ClassifyViewRange(double elemMinZ, double elemMaxZ, double cutZ,
        double bottomZ, double topZ, double depthZ)
    {
        if (elemMinZ > elemMaxZ) (elemMinZ, elemMaxZ) = (elemMaxZ, elemMinZ);
        if (elemMinZ <= cutZ + RangeEpsilon && elemMaxZ >= cutZ - RangeEpsilon) return "cut";
        if (elemMaxZ < cutZ - RangeEpsilon)
        {
            if (elemMaxZ >= bottomZ - RangeEpsilon) return "below_cut_above_bottom";
            if (elemMaxZ >= depthZ - RangeEpsilon) return "view_depth";
            return "below_depth";
        }
        if (elemMinZ <= topZ + RangeEpsilon) return "above_cut_below_top";
        return "above_top";
    }

    // Estimates 2D occlusion in an orthogonal view. An opaque element in front
    // of the target (larger view-space depth) qualifies when it covers the
    // target's center or at least two of its four quadrant sample points.
    internal static long[] Estimate2DOcclusion(IReadOnlyList<ProjectedBox> elements, long targetId,
        NormBox targetBox, double targetDepth, int maxOccluders = 5)
    {
        if (maxOccluders <= 0 || elements.Count == 0) return [];
        double midX = (targetBox.Left + targetBox.Right) / 2;
        double midY = (targetBox.Top + targetBox.Bottom) / 2;
        double lowX = (targetBox.Left * 3 + targetBox.Right) / 4;
        double highX = (targetBox.Left + targetBox.Right * 3) / 4;
        double lowY = (targetBox.Top * 3 + targetBox.Bottom) / 4;
        double highY = (targetBox.Top + targetBox.Bottom * 3) / 4;
        var matches = new List<ProjectedBox>();
        foreach (var candidate in elements)
        {
            if (!candidate.Opaque || candidate.ElementId == targetId) continue;
            if (candidate.Depth <= targetDepth + DepthEpsilon) continue;
            bool coversCenter = candidate.Box.Contains(midX, midY);
            int quadrants = 0;
            if (candidate.Box.Contains(lowX, lowY)) quadrants++;
            if (candidate.Box.Contains(highX, lowY)) quadrants++;
            if (candidate.Box.Contains(lowX, highY)) quadrants++;
            if (candidate.Box.Contains(highX, highY)) quadrants++;
            if (!coversCenter && quadrants < 2) continue;
            matches.Add(candidate);
        }
        return matches
            .OrderByDescending(m => m.Depth).ThenBy(m => m.ElementId)
            .Select(m => m.ElementId).Distinct().Take(maxOccluders).ToArray();
    }
}
