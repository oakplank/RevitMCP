using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace RevitMCP;

// A scaled diagram of the input, independent of Revit. Symbols for fixtures
// show their insertion point and front, not the family's physical extents.
internal static class PlanDrawing
{
    public static byte[] Draw(HousePlan p)
    {
        var hosts = p.Walls.ToDictionary(w => w.Id);
        var points = p.Walls.SelectMany(w => new[] { w.Start, w.End }).Concat(p.Floors.SelectMany(f => f.Boundary))
            .Concat(p.Doors.SelectMany(d => SwingBounds(d, hosts[d.Wall])))
            .Concat(p.Fixtures.SelectMany(f => f.Footprint()))
            .Concat(p.Rooms.Select(r => r.Point)).Concat(p.Roofs.SelectMany(r => r.Boundary)).ToArray();
        double left = points.Min(q => q.X), top = points.Max(q => q.Y);
        double width = points.Max(q => q.X) - left, height = top - points.Min(q => q.Y);
        double pad = p.Walls.Max(w => w.Thickness);
        double scale = Math.Min(1220 / (width + pad), 1050 / (height + pad));
        int wpx = 1380, hpx = Math.Max(660, (int)Math.Ceiling((height + pad) * scale) + 280);
        int columns = p.Stories.Length > 1 ? 2 : 1;
        int count = Math.Max(1, p.Stories.Length);
        // One origin and scale let a reviewer compare setbacks and window alignment directly.
        int tileWidth = count > 4 ? 880 : wpx;
        int tileHeight = (int)Math.Round((double)hpx * tileWidth / wpx);
        using var canvas = new Bitmap(tileWidth * columns, tileHeight * ((count + columns - 1) / columns),
            PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(canvas);
        g.Clear(Color.FromArgb(235, 240, 244));
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        for (int i = 0; i < count; i++)
        {
            PlanStory? story = p.Stories.Length == 0 ? null : p.Stories[i];
            using var tile = new Bitmap(wpx, hpx, PixelFormat.Format24bppRgb);
            DrawStory(tile, story == null ? p : p.On(story), story, left, top, width, height, scale);
            g.DrawImage(tile, i % columns * tileWidth, i / columns * tileHeight, tileWidth, tileHeight);
        }
        using var stream = new MemoryStream();
        canvas.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private static IEnumerable<PlanPoint> SwingBounds(PlanDoor door, PlanWall wall)
    {
        double radius = door.LeafWidth;
        foreach (string leaf in door.Leaves())
        {
            var pivot = door.Pivot(wall, leaf);
            var closed = door.Closed(wall, leaf) - pivot;
            var open = door.Open(wall, leaf) - pivot;
            yield return pivot;
            yield return pivot + closed;
            yield return pivot + open;
            // On a diagonal wall the arc can extend beyond both leaf tips.
            if (closed.X * open.X > 0) yield return new(pivot.X + Math.Sign(open.X) * radius, pivot.Y);
            if (closed.Y * open.Y > 0) yield return new(pivot.X, pivot.Y + Math.Sign(open.Y) * radius);
        }
    }

    private static void DrawStory(Bitmap canvas, HousePlan p, PlanStory? story,
        double left, double top, double width, double height, double scale)
    {
        int wpx = canvas.Width, hpx = canvas.Height;
        var hosts = p.Walls.ToDictionary(w => w.Id);
        PointF XY(PlanPoint q) => new((float)(wpx / 2.0 + (q.X - left - width / 2) * scale),
            (float)(hpx / 2.0 + 16 + (top - q.Y - height / 2) * scale));
        using var g = Graphics.FromImage(canvas);
        g.Clear(Color.White);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var ink = new SolidBrush(Color.FromArgb(34, 51, 68));
        using var slate = new SolidBrush(Color.FromArgb(80, 103, 120));
        using var paper = new SolidBrush(Color.FromArgb(245, 248, 250));
        using var brass = new SolidBrush(Color.FromArgb(213, 106, 24));
        using var teal = new SolidBrush(Color.FromArgb(0, 118, 110));
        using var blue = new SolidBrush(Color.FromArgb(25, 113, 186));
        using var heading = new Font("Segoe UI", 31, FontStyle.Bold, GraphicsUnit.Pixel);
        using var roomFont = new Font("Segoe UI", 18, FontStyle.Bold, GraphicsUnit.Pixel);
        using var small = new Font("Segoe UI", 16, FontStyle.Regular, GraphicsUnit.Pixel);
        using var symbol = new Pen(slate, 2);
        using var door = new Pen(teal, 3);
        using var arc = new Pen(teal, 1.7f) { DashStyle = DashStyle.Dash };
        using var glass = new Pen(blue, 2.4f);
        using var rule = new Pen(Color.FromArgb(207, 217, 224), 1);
        void Label(string text, PointF point, Font font, Brush brush, bool clear = false)
        {
            var size = g.MeasureString(text, font);
            if (clear) g.FillRectangle(Brushes.White, point.X - size.Width / 2, point.Y - size.Height / 2, size.Width, size.Height);
            g.DrawString(text, font, brush, point.X - size.Width / 2, point.Y - size.Height / 2);
        }
        static PointF Offset(PointF pt, float x, float y) => new(pt.X + x, pt.Y + y);
        void Arrow(PointF a, PointF b, Pen pen)
        {
            double angle = Math.Atan2(b.Y - a.Y, b.X - a.X);
            g.DrawLine(pen, a, b);
            foreach (double sign in new[] { -1.0, 1.0 })
                g.DrawLine(pen, b, Offset(b, (float)(-9 * Math.Cos(angle + sign * 0.52)),
                    (float)(-9 * Math.Sin(angle + sign * 0.52))));
        }
        string title = story == null ? "Plan review" : $"{story.Id}    /    {story.Elevation:0.###} ft";
        using var fit = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        g.DrawString(title, heading, ink, new RectangleF(38, 21, 790, 45), fit);
        g.DrawString("Drawing geometry   /   Model +X right, +Y up", small, slate, 41, 68);
        static string Count(int n, string name) => $"{n} {name}{(n == 1 ? "" : "s")}";
        g.DrawString(string.Join("    ", Count(p.Walls.Length, "wall"), Count(p.Doors.Length, "door"),
            Count(p.Windows.Length, "window"), Count(p.Fixtures.Length, "fixture")), roomFont, ink, 854, 43);
        g.DrawLine(rule, 42, 108, wpx - 42, 108);
        foreach (var floor in p.Floors) g.FillPolygon(paper, floor.Boundary.Select(XY).ToArray());
        using var eave = new Pen(Color.FromArgb(119, 144, 165), 1.8f) { DashStyle = DashStyle.Dash };
        foreach (var roof in p.Roofs)
        {
            var b = roof.Boundary;
            g.DrawPolygon(eave, b.Select(XY).ToArray());
            if (!roof.Pitched) continue;
            int edge = roof.Shape == "hip" && roof.EdgeLength(1) > roof.EdgeLength(0) ? 1 : roof.SlopeEdge;
            PlanPoint first = b[edge], last = b[(edge + 1) % 4];
            var run = b[(edge + 3) % 4] - first;
            if (roof.Shape == "shed") Arrow(XY((first + last) * .5 + run * .4), XY((first + last) * .5 + run * .6), eave);
            else
            {
                var inset = roof.Shape == "hip" ? (last - first) * (.5 * run.Length() / (last - first).Length()) : default;
                var a = first + run * .5 + inset;
                var c = last + run * .5 - inset;
                g.DrawLine(eave, XY(a), XY(c));
                if (roof.Shape == "hip")
                {
                    foreach (var tip in new[] { first, first + run }) g.DrawLine(eave, XY(tip), XY(a));
                    foreach (var tip in new[] { last, last + run }) g.DrawLine(eave, XY(tip), XY(c));
                }
            }
        }
        foreach (var wall in p.Walls)
        {
            LineCap Cap(PlanPoint pt) => p.Walls.Any(other => other != wall && (other.Start == pt || other.End == pt))
                ? LineCap.Square : LineCap.Flat;
            using var body = new Pen(ink, (float)Math.Max(1, wall.Thickness * scale))
                { StartCap = Cap(wall.Start), EndCap = Cap(wall.End) };
            g.DrawLine(body, XY(wall.Start), XY(wall.End));
            if (wall.Assembly?.Layers[0].Material.Color is string exterior && wall.Exterior != null)
            {
                var side = wall.Normal(wall.Exterior) * (wall.Thickness * .4);
                using var finish = new Pen(ColorTranslator.FromHtml(exterior), Math.Max(1, body.Width * .2f));
                g.DrawLine(finish, XY(wall.Start + side), XY(wall.End + side));
            }
        }
        void Gap(PlanWall wall, double at, double width)
        {
            using var cut = new Pen(Color.White, (float)(wall.Thickness * scale + 2));
            g.DrawLine(cut, XY(wall.At(at - width / 2)), XY(wall.At(at + width / 2)));
        }
        foreach (var stair in p.Stairs)
        {
            var b = stair.Opening();
            var direction = stair.End - stair.Start;
            var side = direction.Left() * (stair.Width / (2 * direction.Length()));
            g.FillPolygon(Brushes.White, b.Select(XY).ToArray());
            g.DrawPolygon(symbol, b.Select(XY).ToArray());
            for (int i = 0; i < stair.Risers; i++)
            {
                var center = stair.Start + direction * ((double)i / (stair.Risers - 1));
                g.DrawLine(rule, XY(center - side), XY(center + side));
            }
            bool up = story?.Id == stair.Story;
            if (!up && stair.GuardOffset.HasValue) g.DrawLines(door, stair.Guard().Select(XY).ToArray());
            Arrow(XY(stair.Start + direction * (up ? .12 : .88)), XY(stair.Start + direction * (up ? .88 : .12)), door);
            Label(up ? "UP" : "DN", XY(stair.Start + direction * .5 + side * .52), small, teal);
        }
        foreach (var item in p.Windows)
        {
            var wall = hosts[item.Wall];
            Gap(wall, item.At, item.Width);
            var normal = wall.Normal(item.Facing);
            foreach (var sign in new[] { -1, 1 })
            {
                var offset = normal * (wall.Thickness * sign * 0.23);
                g.DrawLine(glass, XY(wall.At(item.At - item.Width / 2) + offset),
                    XY(wall.At(item.At + item.Width / 2) + offset));
            }
            var center = wall.At(item.At);
            Arrow(XY(center), XY(center + normal * (wall.Thickness / 2 + 17 / scale)), glass);
            Label(item.Id, XY(center + normal * (wall.Thickness / 2 + 36 / scale)), small, blue, clear: true);
        }
        foreach (var d in p.Doors) Gap(hosts[d.Wall], d.At, d.Width);
        foreach (var item in p.Fixtures)
        {
            var a = XY(item.Point);
            var saved = g.Save();
            g.TranslateTransform(a.X, a.Y);
            g.RotateTransform((float)-item.Angle);
            float wide = (float)((item.Width ?? 0) * scale);
            float deep = (float)((item.Depth ?? 0) * scale);
            float arrowLength = 32;
            if (item.Anchor == "back_center" && wide > 0 && deep > 0)
            {
                float y = -wide / 2;
                arrowLength = deep + 21;
                if (item.Kind.Equals("toilet", StringComparison.OrdinalIgnoreCase))
                {
                    g.FillEllipse(Brushes.White, deep * .18f, y * .92f, deep * .82f, wide * .92f);
                    g.DrawEllipse(symbol, deep * .18f, y * .92f, deep * .82f, wide * .92f);
                    g.DrawEllipse(symbol, deep * .32f, y * .66f, deep * .58f, wide * .66f);
                    g.FillRectangle(Brushes.White, 0, y, deep * .27f, wide);
                    g.DrawRectangle(symbol, 0, y, deep * .27f, wide);
                }
                else
                {
                    g.FillRectangle(Brushes.White, 0, y, deep, wide);
                    g.DrawRectangle(symbol, 0, y, deep, wide);
                    if (item.Kind.StartsWith("shower", StringComparison.OrdinalIgnoreCase))
                    {
                        g.DrawLine(rule, 0, y, deep, -y);
                        g.DrawLine(rule, 0, -y, deep, y);
                        g.DrawEllipse(symbol, deep / 2 - 5, -5, 10, 10);
                    }
                    else
                    {
                        g.DrawRectangle(symbol, deep * .17f, y * .83f, deep * .71f, wide * .83f);
                        g.DrawLine(symbol, 0, 0, deep * .26f, 0);
                    }
                }
            }
            else if (item.Kind.Equals("toilet", StringComparison.OrdinalIgnoreCase))
            {
                g.FillRectangle(Brushes.White, -13, -13, 9, 26);
                g.DrawRectangle(symbol, -13, -13, 9, 26);
                g.FillEllipse(Brushes.White, -5, -10, 24, 20);
                g.DrawEllipse(symbol, -5, -10, 24, 20);
            }
            else
            {
                g.FillRectangle(Brushes.White, -11, -14, 22, 28);
                g.DrawRectangle(symbol, -11, -14, 22, 28);
                g.DrawEllipse(symbol, -7, -10, 14, 20);
            }
            Arrow(new(Math.Max(deep + 2, 0), 0), new(arrowLength, 0), door);
            g.FillEllipse(ink, -3, -3, 6, 6);
            g.Restore(saved);
            var side = item.Front().Left();
            var center = item.Point + item.Front() * (deep * .5 / scale);
            var shift = side * ((wide / 2 + 23) / scale);
            var label = center + shift;
            if (p.Walls.Any(w => (w.At(Math.Clamp((label - w.Start).Dot(w.Direction()), 0, w.Length())) - label)
                    .Length() < w.Thickness / 2 + 14 / scale))
                label = center - shift;
            Label(item.Id, XY(label), small, slate);
        }
        // Draw swings over fixtures. A filled fixture can otherwise hide the
        // intersecting part of a swing and the door mark needed for review.
        foreach (var d in p.Doors)
        {
            var wall = hosts[d.Wall];
            float r = (float)(scale * d.LeafWidth);
            foreach (string leaf in d.Leaves())
            {
                var a = XY(d.Pivot(wall, leaf));
                var b = XY(d.Closed(wall, leaf));
                var c = XY(d.Open(wall, leaf));
                float start = (float)(Math.Atan2(b.Y - a.Y, b.X - a.X) * 180 / Math.PI);
                float turn = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
                g.DrawArc(arc, a.X - r, a.Y - r, 2 * r, 2 * r, start, turn < 0 ? -90 : 90);
                g.DrawLine(door, a, c);
                g.FillEllipse(brass, a.X - 5, a.Y - 5, 10, 10);
            }
            var labelPoint = d.IsDouble
                ? wall.At(d.At) + wall.Normal(d.Swing) * (d.LeafWidth * 0.55 + (d.HingeOffset ?? 0))
                : d.Pivot(wall) * .4 + d.Closed(wall) * .3 + d.Open(wall) * .3;
            Label(d.Id, XY(labelPoint), small, teal);
        }
        foreach (var room in p.Rooms) Label(room.Name, XY(room.Point), roomFont, ink);
        g.DrawLine(rule, 42, hpx - 79, wpx - 42, hpx - 79);
        g.FillEllipse(brass, 46, hpx - 45, 11, 11);
        g.DrawString("Hinge", small, ink, 67, hpx - 52);
        Arrow(new(164, hpx - 40), new(192, hpx - 40), door);
        g.DrawString("Fixture front", small, ink, 204, hpx - 52);
        Arrow(new(356, hpx - 40), new(384, hpx - 40), glass);
        g.DrawString("Window facing", small, ink, 397, hpx - 52);
        string legend = p.Roofs.Length > 0 ? "Dashed roof    /    " + string.Join("    ", p.Roofs.Select(r =>
            r.Pitched ? $"{r.Shape}  {r.Pitch * 12:0.##}/12" : "flat")) : "Fixture symbols are schematic";
        g.DrawString(legend, small, slate, new RectangleF(605, hpx - 52, 420, 30), fit);
        double length = Math.Pow(10, Math.Floor(Math.Log10(175 / scale)));
        if (length * scale < 34) length *= 5;
        else if (length * scale < 80) length *= 2;
        float x = (float)(wpx - 46 - length * scale);
        g.DrawLine(symbol, x, hpx - 37, wpx - 46, hpx - 37);
        foreach (var end in new[] { x, wpx - 46 }) g.DrawLine(symbol, end, hpx - 43, end, hpx - 31);
        Label($"{length:G4} ft", new(x - 52, hpx - 38), small, ink);
        g.DrawRectangle(rule, 0, 0, wpx - 1, hpx - 1);
    }
}
