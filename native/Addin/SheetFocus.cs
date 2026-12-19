using System.Windows;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Keep the same paper rectangle for both renders. A moving origin would
    // turn a small edit into an apparent change to every line in the viewport.
    internal sealed record SheetFocus(PaperBox Page, PaperBox Frame, long[] Placements)
    {
        internal static SheetFocus Create(Document doc, ElementId id, long[] placements, double margin = 4)
        {
            if (doc.GetElement(id) is not ViewSheet { IsPlaceholder: false } sheet || !sheet.CanBePrinted)
                throw new ArgumentException("Use a printable sheet for placement close-ups.");
            var page = Paper(sheet);
            if (page.Width <= 0 || page.Height <= 0 || placements.Length == 0)
                throw new ArgumentException("A close-up needs a placement on a sheet with a printable area.");
            var items = SheetItems(sheet).ToDictionary(item => item.Id);
            var area = placements.Select(i => items.TryGetValue(i, out var item) ? item.Extent :
                throw new ArgumentException($"Use a placement_id on sheet {sheet.SheetNumber} from get_sheet_layout. No placement {i}."))
                .Aggregate((a, b) => a.Union(b));
            if (!page.Contains(area) || area.Width <= 0 || area.Height <= 0)
                throw new ArgumentException("A placement is outside the sheet. Inspect the full sheet first.");
            return new(page, new(Math.Max(page.Left, area.Left - margin), Math.Max(page.Bottom, area.Bottom - margin),
                Math.Min(page.Right, area.Right + margin), Math.Min(page.Top, area.Top + margin)), placements);
        }

        internal byte[] Render(ViewSheet sheet, string label, int pixels)
        {
            if (Paper(sheet) != Page || !Frame.Contains(Create(sheet.Document, sheet.Id, Placements, 0).Frame))
                throw new InvalidOperationException("The sheet or placement moved outside the comparison area. Compare the whole sheet.");
            // Export at native resolution before cropping. Bound the intermediate
            // render to 24 megapixels including portrait and wide-format sheets.
            double aspect = Page.Height / Page.Width;
            double requested = (pixels - 2) * Page.Width / Math.Max(Frame.Width, Frame.Height);
            double limit = Math.Min(6400 / Math.Max(1, aspect), Math.Sqrt(24_000_000 / aspect));
            int width = (int)Math.Floor(Math.Min(requested, limit));
            if (width < 1) throw new InvalidOperationException("Sheet aspect ratio is too large.");
            using var png = new MemoryStream(ExportPng(sheet.Document, sheet, label, width));
            var source = BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnDemand);
            int w = source.PixelWidth, h = source.PixelHeight;
            if (Math.Abs(w * aspect - h) > Math.Max(2, h * .002))
                throw new InvalidOperationException("The printed image and paper extents differ. Inspect the full sheet.");
            int left = (int)Math.Floor((Frame.Left - Page.Left) * w / Page.Width);
            int top = (int)Math.Floor((Page.Top - Frame.Top) * h / Page.Height);
            int right = Math.Min(w, (int)Math.Ceiling((Frame.Right - Page.Left) * w / Page.Width));
            int bottom = Math.Min(h, (int)Math.Ceiling((Page.Top - Frame.Bottom) * h / Page.Height));
            var crop = new CroppedBitmap(source, new Int32Rect(left, top, right - left, bottom - top));
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(crop));
            using var image = new MemoryStream();
            encoder.Save(image);
            if (image.Length > 8 * 1024 * 1024) throw new IOException("Detail exceeds 8 MiB. Reduce pixel_size.");
            return image.ToArray();
        }
    }
}
