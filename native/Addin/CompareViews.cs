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

    internal static object CompareViews(ElementId id, byte[] before, byte[] after)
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
        }
        return new
        {
            view_id = id.Value, status = count > 0 ? "changed" : "unchanged", width = w, height = h, changed_pixels = count,
            bounds_inclusive_px = count > 0 ? new { left = minX, top = minY, right = maxX, bottom = maxY } : null
        };
    }

    internal static object PngContent(string label, byte[] bytes) =>
        new { view = label, mime_type = "image/png", data = Convert.ToBase64String(bytes) };
}
