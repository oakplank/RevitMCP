namespace RevitMCP.Addin;

// All lengths here are millimetres on paper. Ignore sub-pixel conversion noise
// when a placement touches a margin. Never shrink a drawing to make it fit.
internal readonly record struct PaperBox(double Left, double Bottom, double Right, double Top)
{
    private const double Epsilon = .01;
    internal double Width => Right - Left;
    internal double Height => Top - Bottom;
    internal double X => (Left + Right) / 2;
    internal double Y => (Bottom + Top) / 2;
    internal PaperBox Shift(double x, double y) => new(Left + x, Bottom + y, Right + x, Top + y);
    internal PaperBox? Intersection(PaperBox b)
    {
        var box = new PaperBox(Math.Max(Left, b.Left), Math.Max(Bottom, b.Bottom),
            Math.Min(Right, b.Right), Math.Min(Top, b.Top));
        return box.Width < 0 || box.Height < 0 ? null : box;
    }
    internal PaperBox Union(PaperBox b) => new(Math.Min(Left, b.Left), Math.Min(Bottom, b.Bottom),
        Math.Max(Right, b.Right), Math.Max(Top, b.Top));
    internal bool Contains(PaperBox b) => b.Left >= Left - Epsilon && b.Right <= Right + Epsilon &&
        b.Bottom >= Bottom - Epsilon && b.Top <= Top + Epsilon;
    internal bool Clashes(PaperBox b, double gap) =>
        b.Left < Right + gap - Epsilon && b.Right > Left - gap + Epsilon &&
        b.Bottom < Top + gap - Epsilon && b.Top > Bottom - gap + Epsilon;

    // A blank sheet can use a grid in the requested reading order. Keep the
    // titles on one baseline per row. Fall back to packing if no grid fits.
    internal PaperBox[]? Grid(PaperBox[] boxes, double gap)
    {
        int n = boxes.Length;
        double best = double.MaxValue;
        PaperBox[]? layout = null;
        for (int cols = 1; cols <= n; ++cols)
        {
            int rows = (n + cols - 1) / cols;
            var widths = new double[cols];
            var heights = new double[rows];
            for (int i = 0; i < n; i++)
            {
                widths[i % cols] = Math.Max(widths[i % cols], boxes[i].Width);
                heights[i / cols] = Math.Max(heights[i / cols], boxes[i].Height);
            }
            double w = widths.Sum() + gap * (cols - 1), h = heights.Sum() + gap * (rows - 1);
            if (w > Width || h > Height) continue;
            double score = Math.Abs(Math.Log((w / Width) / (h / Height))) + .65 * (cols * rows - n) / n;
            if (score >= best) continue;
            best = score;
            layout = new PaperBox[n];
            double xSpace = (Width - w) / (cols + 1), ySpace = (Height - h) / (rows + 1);
            double y = Top;
            for (int row = 0; row < rows; row++)
            {
                y -= heights[row] + ySpace;
                double x = Left + xSpace;
                for (int col = 0; col < cols && row * cols + col < n; col++)
                {
                    int index = row * cols + col;
                    var b = boxes[index];
                    layout[index] = b.Shift(x + widths[col] / 2 - b.X, y - b.Bottom);
                    x += widths[col] + gap + xSpace;
                }
                y -= gap;
            }
        }
        return layout;
    }

    // Balanced row-shelf layout in reading order for mixed aspect ratios when
    // uniform column widths do not fit. Aligns titles on one baseline per row
    // and distributes horizontal and vertical whitespace evenly.
    internal PaperBox[]? Rows(PaperBox[] boxes, double gap)
    {
        int n = boxes.Length;
        if (n == 0) return [];
        double frameW = Width, frameH = Height;
        for (int i = 0; i < n; i++)
            if (boxes[i].Width > frameW + Epsilon || boxes[i].Height > frameH + Epsilon) return null;

        // Compute the full DP table once across all row counts r = 1..n (O(n^3) total):
        // dpHeight[i, r] = minimum total row-body height to partition boxes[0..i) into r non-empty rows.
        // Tie-break by minimizing sum of squared slack ratios for balanced row widths.
        var dpHeight = new double[n + 1, n + 1];
        var dpImbalance = new double[n + 1, n + 1];
        var prev = new int[n + 1, n + 1];
        for (int i = 0; i <= n; i++)
            for (int r = 0; r <= n; r++)
            {
                dpHeight[i, r] = double.PositiveInfinity;
                dpImbalance[i, r] = double.PositiveInfinity;
                prev[i, r] = -1;
            }
        dpHeight[0, 0] = 0;
        dpImbalance[0, 0] = 0;

        for (int r = 1; r <= n; r++)
        {
            for (int end = r; end <= n; end++)
            {
                double rowWidth = 0, rowHeight = 0;
                for (int start = end - 1; start >= r - 1; start--)
                {
                    rowWidth += boxes[start].Width + (start < end - 1 ? gap : 0);
                    if (rowWidth > frameW + Epsilon) break;
                    rowHeight = Math.Max(rowHeight, boxes[start].Height);
                    if (double.IsPositiveInfinity(dpHeight[start, r - 1])) continue;
                    double totalH = dpHeight[start, r - 1] + rowHeight;
                    double slack = Math.Max(0, (frameW - rowWidth) / frameW);
                    double imbalance = dpImbalance[start, r - 1] + slack * slack;
                    double prevH = dpHeight[end, r];
                    if (totalH + Epsilon < prevH || (Math.Abs(totalH - prevH) <= Epsilon && imbalance < dpImbalance[end, r]))
                    {
                        dpHeight[end, r] = totalH;
                        dpImbalance[end, r] = imbalance;
                        prev[end, r] = start;
                    }
                }
            }
        }

        double bestScore = double.MaxValue;
        List<(int Start, int End, double RowWidth, double RowHeight)>? bestRows = null;

        for (int rowCount = 1; rowCount <= n; rowCount++)
        {
            double sumHeight = dpHeight[n, rowCount] + gap * (rowCount - 1);
            if (double.IsPositiveInfinity(sumHeight) || sumHeight > frameH + Epsilon) continue;

            var candidate = new List<(int Start, int End, double RowWidth, double RowHeight)>(rowCount);
            int cur = n;
            for (int r = rowCount; r >= 1; r--)
            {
                int start = prev[cur, r];
                double rw = 0, rh = 0;
                for (int k = start; k < cur; k++)
                {
                    rw += boxes[k].Width + (k > start ? gap : 0);
                    rh = Math.Max(rh, boxes[k].Height);
                }
                candidate.Add((start, cur, rw, rh));
                cur = start;
            }
            candidate.Reverse();
            double maxRowW = candidate.Max(row => row.RowWidth);
            double meanSlack = candidate.Average(row => Math.Max(0, (frameW - row.RowWidth) / frameW));
            double aspectPenalty = Math.Abs(Math.Log(Math.Max(1e-6, maxRowW / frameW) / Math.Max(1e-6, sumHeight / frameH)));
            double score = aspectPenalty + 0.5 * meanSlack + 0.35 * dpImbalance[n, rowCount] / rowCount;
            if (score < bestScore)
            {
                bestScore = score;
                bestRows = candidate;
            }
        }

        if (bestRows == null) return null;
        var layout = new PaperBox[n];
        double totalContentH = bestRows.Sum(r => r.RowHeight) + gap * (bestRows.Count - 1);
        double ySpace = Math.Max(0, Height - totalContentH) / (bestRows.Count + 1);
        double y = Top;
        foreach (var row in bestRows)
        {
            y -= row.RowHeight + ySpace;
            int count = row.End - row.Start;
            double xSpace = Math.Max(0, Width - row.RowWidth) / (count + 1);
            double x = Left + xSpace;
            for (int i = row.Start; i < row.End; i++)
            {
                var b = boxes[i];
                layout[i] = b.Shift(x - b.Left, y - b.Bottom);
                x += b.Width + gap + xSpace;
            }
            y -= gap;
        }
        return layout;
    }

    // A top-left feasible corner touches the frame or the edge of a neighbour.
    // Sweep the distinct row heights, skipping blocked horizontal intervals.
    internal PaperBox? Fit(PaperBox box, IEnumerable<PaperBox> occupied, double gap)
    {
        if (box.Width > Width + Epsilon || box.Height > Height + Epsilon) return null;
        var obstacles = occupied.OrderBy(b => b.Left).ToArray();
        double yMax = Top;
        var rows = obstacles.Select(b => b.Bottom - gap).Where(y => y < yMax).Distinct().OrderDescending().Prepend(yMax);
        foreach (double top in rows)
        {
            if (top - box.Height < Bottom - Epsilon) break;
            var slot = box.Shift(Left - box.Left, top - box.Top);
            foreach (var b in obstacles)
            {
                if (b.Left >= slot.Right + gap - Epsilon) break;
                if (slot.Clashes(b, gap)) slot = slot.Shift(b.Right + gap - slot.Left, 0);
            }
            if (Contains(slot)) return slot;
        }
        return null;
    }
}
