using System.Text.Json;
using System.Windows.Media.Imaging;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private const double PaperMm = 304.8;

    private static FamilySymbol[] TitleBlockTypes(Document doc)
    {
        using var collector = new FilteredElementCollector(doc);
        return collector.OfCategory(BuiltInCategory.OST_TitleBlocks).OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>().OrderBy(t => t.FamilyName).ThenBy(t => t.Id.Value).ToArray();
    }

    private static object TitleBlocks(Document doc, JsonElement args) =>
        Page(args, "title_blocks", TitleBlockTypes(doc), t => new
        {
            titleblock_id = t.Id.Value, family = t.FamilyName, name = ((Element)t).Name
        });

    private static ViewSheet NewSheet(Document doc, JsonElement args)
    {
        string? name = Text(args, "titleblock_name");
        bool byId = args.TryGetProperty("titleblock_id", out var key);
        ElementId block = ElementId.InvalidElementId;
        if (byId || name != null)
        {
            if (byId && name != null) throw new ArgumentException("Use titleblock_id or titleblock_name.");
            var types = TitleBlockTypes(doc).Where(t => byId ? t.Id.Value == ParseId(key)
                : ((Element)t).Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (types.Length != 1) throw new ArgumentException("Missing or ambiguous title block. Use list_title_blocks and titleblock_id.");
            block = types[0].Id;
        }
        var sheet = ViewSheet.Create(doc, block);
        NameSheet(sheet, args);
        doc.Regenerate();
        return sheet;
    }

    private static void NameSheet(ViewSheet sheet, JsonElement args)
    {
        if (args.TryGetProperty("sheet_number", out _)) sheet.SheetNumber = Nonblank(args, "sheet_number");
        if (args.TryGetProperty("sheet_name", out _)) sheet.Name = Nonblank(args, "sheet_name");
    }

    private static ViewSheet TargetSheet(Document doc, JsonElement args)
    {
        if (args.TryGetProperty("placement_id", out _))
        {
            var item = Required<Element>(doc, args, "placement_id");
            if (item is Viewport or ScheduleSheetInstance && doc.GetElement(item.OwnerViewId) is ViewSheet owner) return owner;
            throw new ArgumentException("Select a viewport or schedule placement.");
        }
        var name = Text(args, "target_sheet_name");
        bool byId = args.TryGetProperty("target_sheet_id", out _);
        if (!byId && name == null) return NewSheet(doc, args);
        if (new[] { "sheet_number", "sheet_name", "titleblock_id", "titleblock_name" }.Any(k => args.TryGetProperty(k, out _)))
            throw new ArgumentException("Omit new sheet fields when targeting an existing sheet.");
        if (name == null) return Required<ViewSheet>(doc, args, "target_sheet_id");
        if (byId) throw new ArgumentException("Use either target_sheet_id or target_sheet_name.");
        using var collector = new FilteredElementCollector(doc);
        var matches = collector.OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
            .Where(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : throw new ArgumentException("Missing or ambiguous target sheet. Use list_sheets and target_sheet_id.");
    }

    private static PaperBox Paper(ViewSheet sheet)
    {
        var outline = sheet.Outline;
        return new(outline.Min.U * PaperMm, outline.Min.V * PaperMm, outline.Max.U * PaperMm, outline.Max.V * PaperMm);
    }

    private sealed record SheetArea(PaperBox Frame, double Gap, string Source);

    private static SheetArea WorkingArea(ViewSheet sheet, PaperBox paper, JsonElement args)
    {
        double gap = args.TryGetProperty("gap_mm", out var spacing) ? spacing.GetDouble() : 8;
        PaperBox Inset(double l, double b, double r, double t) =>
            new(paper.Left + l, paper.Bottom + b, paper.Right - r, paper.Top - t);
        if (sheet.IsPlaceholder || paper.Width <= 0 || paper.Height <= 0)
            return new(default, gap, sheet.IsPlaceholder ? "placeholder" : "no_print_extent");
        if (args.TryGetProperty("margins_mm", out var edges))
            return new(Inset(edges[0].GetDouble(), edges[1].GetDouble(), edges[2].GetDouble(), edges[3].GetDouble()), gap, "explicit");
        using var collector = new FilteredElementCollector(sheet.Document);
        if (!collector.OfCategory(BuiltInCategory.OST_TitleBlocks).OwnedByView(sheet.Id).WhereElementIsNotElementType().Any())
            return new(Inset(15, 15, 15, 15), gap, "no_title_block");

        // Title block families do not expose their printed lines as model
        // geometry. Read a small native export. Only near-continuous rules in
        // the outer 30% qualify, so grid dashes and text do not define borders.
        if (sheet.CanBePrinted && paper.Width > 0 && paper.Height > 0 && paper.Height / paper.Width < 4)
        {
            using var image = new MemoryStream(ExportPng(sheet.Document, sheet, "layout", 960));
            var gray = new FormatConvertedBitmap(BitmapFrame.Create(image, BitmapCreateOptions.None,
                BitmapCacheOption.OnLoad), System.Windows.Media.PixelFormats.Gray8, null, 0);
            int w = gray.PixelWidth, h = gray.PixelHeight;
            var pixels = new byte[w * h];
            gray.CopyPixels(pixels, w, 0);
            var cols = new int[w];
            var rows = new int[h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (pixels[y * w + x] < 202) { cols[x]++; rows[y]++; }

            static int Border(int[] counts, int length, bool reverse)
            {
                for (int i = counts.Length * 3 / 10; i > 1; i--)
                    if (counts[reverse ? counts.Length - 1 - i : i] > length * .78) return i;
                return 0;
            }
            int left = Border(cols, h, false), right = Border(cols, h, true);
            int top = Border(rows, w, false), bottom = Border(rows, w, true);
            if (left > 0 && right > 0 && top > 0 && bottom > 0 &&
                Math.Abs((double)w / h / (paper.Width / paper.Height) - 1) < .01)
            {
                double dx = paper.Width / w, dy = paper.Height / h;
                return new(Inset(left * dx + 6, bottom * dy + 6, right * dx + 6, top * dy + 6), gap, "sheet_image");
            }
        }
        return new(Inset(.06 * paper.Width, .18 * paper.Height, .2 * paper.Width, .06 * paper.Height), gap, "estimated");
    }

    private sealed record SheetPlacement(Element Item, ElementId ViewId, PaperBox Box, PaperBox? Label)
    {
        internal PaperBox Extent => Label is { } title ? Box.Union(title) : Box;
        internal long Id => Item.Id.Value;
    }

    private static SheetPlacement Measure(Element item, ViewSheet sheet)
    {
        static PaperBox Rect(XYZ a, XYZ b) => new(a.X * PaperMm, a.Y * PaperMm, b.X * PaperMm, b.Y * PaperMm);
        if (item is Viewport p)
        {
            using var box = p.GetBoxOutline();
            using var label = p.GetLabelOutline();
            return new(p, p.ViewId, Rect(box.MinimumPoint, box.MaximumPoint),
                label == null || label.IsEmpty ? null : Rect(label.MinimumPoint, label.MaximumPoint));
        }
        var schedule = (ScheduleSheetInstance)item;
        using var bounds = schedule.get_BoundingBox(sheet) ??
            throw new InvalidOperationException($"Schedule {schedule.ScheduleId.Value} has no measurable sheet bounds.");
        return new(schedule, schedule.ScheduleId, Rect(bounds.Min, bounds.Max), null);
    }

    private static SheetPlacement[] SheetItems(ViewSheet sheet)
    {
        if (sheet.IsPlaceholder) return [];
        var doc = sheet.Document;
        using var collector = new FilteredElementCollector(doc);
        var schedules = collector.OfClass(typeof(ScheduleSheetInstance)).OwnedByView(sheet.Id)
            .Cast<ScheduleSheetInstance>().Where(s => !s.IsTitleblockRevisionSchedule);
        return sheet.GetAllViewports().Select(doc.GetElement).Concat(schedules)
            .OrderBy(e => e.Id.Value).Select(e => Measure(e, sheet)).ToArray();
    }

    private static object SheetLayout(ViewSheet sheet, JsonElement args, Dictionary<long, PaperBox>? verify = null, SheetArea? measuredArea = null)
    {
        var doc = sheet.Document;
        using var collector = new FilteredElementCollector(doc);
        var blocks = sheet.IsPlaceholder ? [] : collector.OfCategory(BuiltInCategory.OST_TitleBlocks).OwnedByView(sheet.Id)
            .WhereElementIsNotElementType().Select(e => new { id = e.Id.Value, titleblock_id = e.GetTypeId().Value, name = e.Name }).ToArray();
        var items = SheetItems(sheet);
        var paper = sheet.IsPlaceholder ? default : Paper(sheet);
        var (frame, gap, source) = measuredArea ?? WorkingArea(sheet, paper, args);
        var conflicts = new List<string>();
        var changed = verify?.Keys.ToHashSet() ?? [];
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (verify != null && verify.TryGetValue(item.Id, out var expected) &&
                (Math.Abs(item.Box.X - expected.X) > .1 || Math.Abs(item.Box.Y - expected.Y) > .1))
                throw new ArgumentException($"Revit moved placement {item.Id}. Review layout.");
            void Conflict(string message, long? other = null)
            {
                if (changed.Contains(item.Id) || other.HasValue && changed.Contains(other.Value))
                    throw new ArgumentException(message);
                if (conflicts.Count < 100) conflicts.Add(message);
            }
            if (!frame.Contains(item.Extent)) Conflict($"Placement {item.Id} crosses the working area.");
            for (int j = 0; j < i; j++)
                if (item.Extent.Clashes(items[j].Extent, gap))
                    Conflict($"Placements {items[j].Id} and {item.Id} overlap or violate the gap.", items[j].Id);
        }
        if (changed.Except(items.Select(x => x.Id)).Any()) throw new ArgumentException("Revit dropped a placement.");
        static double Round(double mm) => Math.Round(mm, 3);
        double[] Bounds(PaperBox box) => [Round(box.Left - paper.Left), Round(box.Bottom - paper.Bottom),
            Round(box.Right - paper.Left), Round(box.Top - paper.Bottom)];
        return new
        {
            status = "success", sheet_id = sheet.Id.Value, sheet_number = sheet.SheetNumber, sheet_name = sheet.Name,
            placeholder = sheet.IsPlaceholder, title_blocks = blocks, width_mm = Round(paper.Width), height_mm = Round(paper.Height),
            frame_mm = Bounds(frame), frame_source = source, gap_mm = gap, conflicts, affected_placements = changed.Order().ToArray(),
            placements = items.Select(i => new
            {
                placement_id = i.Id, view_id = i.ViewId.Value, name = doc.GetElement(i.ViewId)?.Name,
                kind = i.Item is Viewport ? "viewport" : "schedule",
                segment_index = (i.Item as ScheduleSheetInstance)?.SegmentIndex,
                center_mm = new[] { Round(i.Box.X - paper.Left), Round(i.Box.Y - paper.Bottom) },
                bounds_mm = Bounds(i.Box), label_mm = i.Label is { } title ? Bounds(title) : null
            }).ToArray(),
            note = "label_mm gives each viewport title separately. Check artwork and sheet notes in the image. Use explicit margins for custom title blocks."
        };
    }

    private static Element PlaceItem(UIDocument ui, ViewSheet sheet, JsonElement item, SheetPlacement[] existing)
    {
        if (item.TryGetProperty("placement_id", out var placement))
        {
            if (new[] { "view_id", "view_name", "segment_index" }.Any(k => item.TryGetProperty(k, out _)))
                throw new ArgumentException("For a move supply placement_id alone with an optional center_mm.");
            var current = existing.FirstOrDefault(p => p.Id == ParseId(placement))?.Item ??
                throw new ArgumentException($"Placement {placement} is not on this sheet.");
            if (current.Pinned) throw new ArgumentException($"Placement {placement} is pinned.");
            return current;
        }
        var view = ResolveView(ui, item, true);
        var doc = sheet.Document;
        bool split = item.TryGetProperty("segment_index", out var segment);
        if (view is ViewSchedule schedule)
        {
            if (schedule.IsTitleblockRevisionSchedule || schedule.IsInternalKeynoteSchedule)
                throw new ArgumentException("System schedules cannot be placed.");
            int segmentCount = schedule.GetSegmentCount();
            if (split)
            {
                int index = segment.GetInt32();
                if (index >= segmentCount)
                    throw new ArgumentException($"Schedule '{schedule.Name}' has {segmentCount} segment(s) (valid segment_index: 0..{segmentCount - 1}). Split it first with split_schedule.");
                if (existing.Any(e => e.ViewId == view.Id && ((ScheduleSheetInstance)e.Item).SegmentIndex == index))
                    throw new ArgumentException($"Schedule segment {index} is already placed. Use its placement_id.");
                return ScheduleSheetInstance.Create(doc, sheet.Id, view.Id, XYZ.Zero, index);
            }
            if (schedule.IsSplit())
                throw new ArgumentException($"Schedule '{schedule.Name}' is split into {segmentCount} segments. Supply segment_index (0..{segmentCount - 1}) for each segment.");
            if (existing.Any(e => e.ViewId == view.Id))
                throw new ArgumentException("Schedule already placed. Use its placement_id.");
            return ScheduleSheetInstance.Create(doc, sheet.Id, view.Id, XYZ.Zero);
        }
        if (split) throw new ArgumentException("segment_index is for schedules only.");
        if (!Viewport.CanAddViewToSheet(doc, sheet.Id, view.Id))
            throw new ArgumentException($"Revit cannot add {view.Name} to this sheet. Check its current placement.");
        return Viewport.Create(doc, sheet.Id, view.Id, XYZ.Zero);
    }

    private static BimResult EditSheet(UIDocument ui, string op, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        if (op == "update_sheet" && !args.TryGetProperty("sheet_number", out _) && !args.TryGetProperty("sheet_name", out _))
            throw new ArgumentException("Provide sheet_name or sheet_number.");
        var sheet = op switch
        {
            "create_sheet" => NewSheet(doc, args),
            "update_sheet" => Required<ViewSheet>(doc, args, "sheet_id"),
            _ => TargetSheet(doc, args)
        };
        if (op == "update_sheet") NameSheet(sheet, args);
        if (op is "update_sheet" or "create_sheet")
            return new(() => SheetLayout(sheet, args), ViewId: sheet.Id, ResultIds: [sheet.Id]);
        if (sheet.IsPlaceholder) throw new ArgumentException("A placeholder cannot host views.");
        bool batch = args.TryGetProperty("placements", out var list);
        if (batch && new[] { "view_id", "view_name", "center_mm", "segment_index" }.Any(k => args.TryGetProperty(k, out _)))
            throw new ArgumentException("Use a single view or placements, not both.");
        var paper = Paper(sheet);
        var area = WorkingArea(sheet, paper, args);
        var (frame, gap, _) = area;
        if (frame.Width <= 0 || frame.Height <= 0) throw new ArgumentException("No working area. Select a titleblock_id from list_title_blocks or reduce the margins.");
        var existing = SheetItems(sheet);
        bool reflow = Text(args, "arrange") == "reflow";
        bool hasSingleSpec = !batch && new[] { "view_id", "view_name", "placement_id" }.Any(k => args.TryGetProperty(k, out _));
        var pending = new Dictionary<long, (Element Item, JsonElement? Spec)>();
        if (reflow && !batch)
            foreach (var current in existing)
                if (!current.Item.Pinned) pending.Add(current.Id, (current.Item, null));
        var specs = batch ? list.EnumerateArray().ToArray() : (hasSingleSpec || !reflow ? [args] : Array.Empty<JsonElement>());
        foreach (var spec in specs)
        {
            token.ThrowIfCancellationRequested();
            var item = PlaceItem(ui, sheet, spec, existing);
            if (reflow && !batch && pending.ContainsKey(item.Id.Value)) pending[item.Id.Value] = (item, spec);
            else if (!pending.TryAdd(item.Id.Value, (item, spec))) throw new ArgumentException("Each placement can move only once.");
        }
        if (reflow && batch)
            foreach (var current in existing)
                if (!current.Item.Pinned && !pending.ContainsKey(current.Id))
                    pending.Add(current.Id, (current.Item, null));
        if (reflow && pending.Count == 0)
            throw new ArgumentException("No unpinned placements to arrange on this sheet.");
        if (reflow && pending.Count > 40)
            throw new ArgumentException($"Sheet reflow supports at most 40 unpinned placements (found {pending.Count}). Pin fixed drawings or place with explicit center_mm.");
        token.ThrowIfCancellationRequested();
        doc.Regenerate();
        if (pending.Values.Select(x => x.Item).OfType<ScheduleSheetInstance>()
            .GroupBy(x => (x.ScheduleId, x.SegmentIndex)).Any(g => g.Count() > 1))
            throw new ArgumentException("Cannot place the same schedule segment twice.");
        var measured = pending.Values.Select(p => (Content: Measure(p.Item, sheet), Spec: p.Spec)).ToArray();
        var occupied = existing.Where(p => !pending.ContainsKey(p.Id)).Select(p => p.Extent).ToList();
        bool center = occupied.Count == 0 && measured.All(p => p.Spec is not { } s || !s.TryGetProperty("center_mm", out _));
        var extents = measured.Select(p => p.Content.Extent).ToArray();
        var layout = center ? (frame.Grid(extents, gap) ?? frame.Rows(extents, gap)) : null;
        var auto = layout == null ? null : measured.Select((p, i) => (p.Content.Id, Box: layout[i])).ToDictionary(p => p.Id, p => p.Box);
        var destinations = new Dictionary<long, PaperBox>();
        foreach (var (part, spec) in measured.OrderByDescending(p => p.Spec is { } s && s.TryGetProperty("center_mm", out _))
            .ThenByDescending(p => p.Content.Extent.Height).ThenByDescending(p => p.Content.Extent.Width))
        {
            token.ThrowIfCancellationRequested();
            var box = part.Box;
            var all = part.Extent;
            string label = doc.GetElement(part.ViewId).Name;
            if (spec is { } s && s.TryGetProperty("center_mm", out var pt))
            {
                var dx = pt[0].GetDouble() + paper.Left - box.X;
                var dy = pt[1].GetDouble() + paper.Bottom - box.Y;
                all = all.Shift(dx, dy);
                if (!frame.Contains(all) || occupied.Any(b => b.Clashes(all, gap)))
                    throw new ArgumentException($"{label} conflicts with another drawing or the sheet margins. Check get_sheet_layout or omit center_mm.");
            }
            else if (auto != null) all = auto[part.Id];
            else
            {
                string hint = "";
                if (part.Item is Viewport && doc.GetElement(part.ViewId) is View v && v.CropBoxActive && v.Scale > 0 &&
                    v is not View3D { IsPerspective: true } && v.CropBox is { } crop)
                {
                    using (crop)
                    {
                        double cw = (crop.Max.X - crop.Min.X) * PaperMm / v.Scale;
                        double ch = (crop.Max.Y - crop.Min.Y) * PaperMm / v.Scale;
                        if (box.Width > cw + 25 || box.Height > ch + 25)
                            hint = $" Crop box is {cw:F1} x {ch:F1} mm — uncropped annotations, sections, reference planes or datums extend past the crop. Run fit_view_crop with hide_overflow_annotations=true.";
                    }
                }
                all = frame.Fit(all, occupied, gap) ?? throw new ArgumentException(
                    $"No free rectangle for {label} ({all.Width:F1} x {all.Height:F1} mm with title). Check scale, crop and margins.{hint}");
            }
            occupied.Add(all);
            destinations[part.Id] = box.Shift(all.Left - part.Extent.Left, all.Bottom - part.Extent.Bottom);
        }
        var union = occupied.Aggregate((a, b) => a.Union(b));
        foreach (var (part, _) in measured)
        {
            var target = destinations[part.Id];
            if (center && layout == null) destinations[part.Id] = target = target.Shift(frame.X - union.X, frame.Y - union.Y);
            if (part.Item is Viewport viewport)
                viewport.SetBoxCenter(new XYZ(target.X / PaperMm, target.Y / PaperMm, 0));
            else if (part.Item is ScheduleSheetInstance schedule)
                schedule.Point += new XYZ((target.X - part.Box.X) / PaperMm, (target.Y - part.Box.Y) / PaperMm, 0);
        }
        return new(() => SheetLayout(sheet, args, destinations, area), ViewId: sheet.Id, ResultIds: [sheet.Id]);
    }
}
