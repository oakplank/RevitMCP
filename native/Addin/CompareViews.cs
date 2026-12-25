using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    internal static byte[] ViewPng(Document doc, ElementId id, string label, int size)
    {
        if (doc.GetElement(id) is not View { IsTemplate: false } view)
            throw new ArgumentException("Select an existing, printable, non-template capture view.");
        return ExportPng(doc, view, label, size);
    }

    internal static object CompareViews(ElementId id, byte[] before, byte[] after, List<object>? areas = null)
    {
        using var left = new MemoryStream(before);
        using var right = new MemoryStream(after);
        static BitmapSource Open(Stream input) => new FormatConvertedBitmap(
            BitmapFrame.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnDemand), PixelFormats.Bgra32, null, 0);
        var a = Open(left);
        var b = Open(right);
        int w = a.PixelWidth, h = a.PixelHeight;
        if (b.PixelWidth != w || b.PixelHeight != h)
            return new { view_id = id.Value, status = "different_dimensions", before = new[] { w, h }, after = new[] { b.PixelWidth, b.PixelHeight } };
        if ((long)w * h > 10_000_000)
            return new { view_id = id.Value, status = "too_large", width = w, height = h };
        int[] first = new int[w * h], last = new int[first.Length];
        a.CopyPixels(first, w * 4, 0);
        b.CopyPixels(last, w * 4, 0);
        // Keep the exact pixel count and global bounds for the client. For the
        // review window, also group nearby changes during this same pass.
        const int tile = 48;
        int columns = (w + tile - 1) / tile, rows = (h + tile - 1) / tile;
        var cells = areas == null ? null : new (int L, int T, int R, int B)?[columns * rows];
        int minX = w, minY = h, maxX = -1, maxY = -1, count = 0;
        for (int i = 0; i < first.Length; ++i)
        {
            if (first[i] == last[i]) continue;
            ++count;
            int x = i % w, y = i / w;
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
            if (cells != null)
            {
                ref var cell = ref cells[y / tile * columns + x / tile];
                cell = cell is { } c ? (Math.Min(c.L, x), Math.Min(c.T, y), Math.Max(c.R, x), Math.Max(c.B, y)) : (x, y, x, y);
            }
        }
        if (areas != null && cells != null)
        {
            var open = new Stack<int>();
            for (int start = 0; start < cells.Length; ++start)
            {
                if (cells[start] is not { } box) continue;
                // For a dense sheet, fall back to the whole change instead of
                // quietly omitting regions beyond the navigation limit.
                if (areas.Count == 12) { areas.Clear(); break; }
                open.Push(start);
                while (open.TryPop(out int i))
                {
                    if (cells[i] is not { } c) continue;
                    cells[i] = null;
                    box = (Math.Min(box.L, c.L), Math.Min(box.T, c.T), Math.Max(box.R, c.R), Math.Max(box.B, c.B));
                    for (int y = Math.Max(0, i / columns - 1); y <= Math.Min(rows - 1, i / columns + 1); ++y)
                        for (int x = Math.Max(0, i % columns - 1); x <= Math.Min(columns - 1, i % columns + 1); ++x)
                            if (cells[y * columns + x] != null) open.Push(y * columns + x);
                }
                areas.Add(new { left = box.L, top = box.T, right = box.R, bottom = box.B });
            }
        }
        return new
        {
            view_id = id.Value, status = count > 0 ? "changed" : "unchanged", width = w, height = h, changed_pixels = count,
            bounds_inclusive_px = count > 0 ? new { left = minX, top = minY, right = maxX, bottom = maxY } : null
        };
    }

    internal static object PngContent(string label, byte[] bytes) =>
        new ViewImage(label, bytes);
}
