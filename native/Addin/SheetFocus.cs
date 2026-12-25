using System.Windows;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Keep the same paper rectangle for both renders. A moving origin would
    // turn a small edit into an apparent change to every line in the viewport.
    internal sealed record SheetFocus(PaperBox Page, PaperBox Frame, long[] Placements, bool Clipped)
    {
        internal static SheetFocus Create(Document doc, ElementId id, long[] placements, double margin = 4, bool allowClipping = false)
        {
            if (doc.GetElement(id) is not ViewSheet { IsPlaceholder: false } sheet || !sheet.CanBePrinted)
                throw new ArgumentException("Use a printable sheet for placement close-ups.");
            var page = Paper(sheet);
            if (page.Width <= 0 || page.Height <= 0 || placements.Length == 0)
                throw new ArgumentException("A close-up needs a placement on a sheet with a printable area.");
            var items = SheetItems(sheet).ToDictionary(item => item.Id);
            var clipped = false;
            var area = placements.Select(i =>
            {
                if (!items.TryGetValue(i, out var item))
                    throw new ArgumentException($"Use a placement_id on sheet {sheet.SheetNumber} from get_sheet_layout. No placement {i}.");
                if (page.Intersection(item.Extent) is not { Width: > 0, Height: > 0 } box)
                    throw new ArgumentException($"Placement {i} is outside the sheet. Inspect the full sheet first.");
                if (!page.Contains(item.Extent)) clipped = true;
                return box;
            }).Aggregate((a, b) => a.Union(b));
            if (clipped && !allowClipping)
                throw new ArgumentException("A placement extends past the sheet edge. Compare the whole sheet.");
            return new(SheetImageBounds(sheet), new(Math.Max(page.Left, area.Left - margin), Math.Max(page.Bottom, area.Bottom - margin),
                Math.Min(page.Right, area.Right + margin), Math.Min(page.Top, area.Top + margin)), placements, clipped);
        }

        internal byte[] Render(ViewSheet sheet, string label, int pixels) => Render(sheet, label, pixels, out _);

        internal byte[] Render(ViewSheet sheet, string label, int pixels, out PaperBox actual)
        {
            if (SheetImageBounds(sheet) != Page || !Frame.Contains(Create(sheet.Document, sheet.Id, Placements, 0, Clipped).Frame))
                throw new InvalidOperationException("The sheet or placement moved outside the comparison area. Compare the whole sheet.");
            return RenderRegion(sheet, label, Page, Frame, pixels, out actual);
        }
    }

    // The printable outline can include grid bubbles well outside a view's crop.
    // Use the same pixel mapping for model details and viewport close-ups.
    private static byte[] RenderRegion(View view, string label, PaperBox page, PaperBox frame, int pixels) =>
        RenderRegion(view, label, page, frame, pixels, out _);

    private static byte[] RenderRegion(View view, string label, PaperBox page, PaperBox frame, int pixels, out PaperBox actual)
    {
        if (page.Width <= 0 || page.Height <= 0 || frame.Width <= 0 || frame.Height <= 0 || !page.Contains(frame))
            throw new InvalidOperationException("The detail does not fit the printed view. Inspect the full view.");
        // Export at native resolution before cropping. Bound the intermediate
        // render to 24 megapixels including portrait and wide-format sheets.
        double aspect = page.Height / page.Width;
        double requested = (pixels - 2) * page.Width / Math.Max(frame.Width, frame.Height);
        double limit = Math.Min(6400 / Math.Max(1, aspect), Math.Sqrt(24_000_000 / aspect));
        int width = (int)Math.Floor(Math.Min(requested, limit));
        if (width < 1) throw new InvalidOperationException("Drawing aspect ratio is too large.");
        using var png = new MemoryStream(ExportPng(view.Document, view, label, width));
        var source = BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnDemand);
        int w = source.PixelWidth, h = source.PixelHeight;
        if (Math.Abs(w * aspect - h) > Math.Max(2, h * .002))
            throw new InvalidOperationException("The printed image and paper extents differ. Inspect the full view.");
        int left = Math.Max(0, (int)Math.Floor((frame.Left - page.Left) * w / page.Width));
        int top = Math.Max(0, (int)Math.Floor((page.Top - frame.Top) * h / page.Height));
        int right = Math.Min(w, (int)Math.Ceiling((frame.Right - page.Left) * w / page.Width));
        int bottom = Math.Min(h, (int)Math.Ceiling((page.Top - frame.Bottom) * h / page.Height));
        // Round-trip the integer crop edges so point lookups use the PNG's exact field of view.
        actual = new(page.Left + left * page.Width / w, page.Top - bottom * page.Height / h,
            page.Left + right * page.Width / w, page.Top - top * page.Height / h);
        var crop = new CroppedBitmap(source, new Int32Rect(left, top, right - left, bottom - top));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(crop));
        using var image = new MemoryStream();
        encoder.Save(image);
        if (image.Length > 8 * 1024 * 1024) throw new IOException("Detail exceeds 8 MiB. Reduce pixel_size.");
        return image.ToArray();
    }
}
