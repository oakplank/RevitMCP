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

    private static ElementId SheetTitleBlock(Document doc, JsonElement args)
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
        return block;
    }

    private static ViewSheet NewSheet(Document doc, JsonElement args)
    {
        var sheet = ViewSheet.Create(doc, SheetTitleBlock(doc, args));
        NameSheet(sheet, args);
        doc.Regenerate();
        return sheet;
    }

    private static FamilyInstance AddSheetFrame(ViewSheet sheet, ElementId typeId)
    {
        if (sheet.IsPlaceholder) throw new ArgumentException("A placeholder sheet cannot host a title block.");
        var doc = sheet.Document;
        using var blocks = new FilteredElementCollector(doc);
        if (blocks.OfCategory(BuiltInCategory.OST_TitleBlocks).OwnedByView(sheet.Id).WhereElementIsNotElementType().Any())
            throw new ArgumentException("This sheet already has a title block. Inspect get_sheet_layout before changing the existing block.");
        var type = (FamilySymbol)doc.GetElement(typeId);
        if (!type.IsActive) type.Activate();
        var block = doc.Create.NewFamilyInstance(XYZ.Zero, type, sheet);
        doc.Regenerate();
        // Title block insertion points vary. Keep existing drawings fixed and
        // align the lower left of the new paper to the sheet coordinate origin.
        using var box = block.get_BoundingBox(sheet) ?? throw new InvalidOperationException("Cannot measure the title block.");
        var shift = new XYZ(-box.Min.X, -box.Min.Y, 0);
        if (!shift.IsZeroLength()) ElementTransformUtils.MoveElement(doc, block.Id, shift);
        return block;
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

    // The sheet image includes objects parked outside the title block.
    // Keep that larger rectangle for pixel mapping, never for placement
    // when the title block gives a verifiable paper size.
    private static PaperBox SheetImageBounds(ViewSheet sheet)
    {
        var outline = sheet.Outline;
        return new(outline.Min.U * PaperMm, outline.Min.V * PaperMm, outline.Max.U * PaperMm, outline.Max.V * PaperMm);
    }

    private static PaperBox Paper(ViewSheet sheet) => Paper(sheet, out _);

    private static PaperBox Paper(ViewSheet sheet, out bool measured)
    {
        measured = false;
        if (sheet.IsPlaceholder) return default;
        var image = SheetImageBounds(sheet);
        using var collector = new FilteredElementCollector(sheet.Document);
        var blocks = collector.OfCategory(BuiltInCategory.OST_TitleBlocks).OwnedByView(sheet.Id)
            .WhereElementIsNotElementType().Take(2).ToArray();
        if (blocks.Length != 1) return image;

        // A family's insertion point need not be its lower left corner.
        var block = blocks[0];
        double width = (block.get_Parameter(BuiltInParameter.SHEET_WIDTH)?.AsDouble() ?? 0) * PaperMm;
        double height = (block.get_Parameter(BuiltInParameter.SHEET_HEIGHT)?.AsDouble() ?? 0) * PaperMm;
        if (width <= 0 || height <= 0) return image;
        using var box = block.get_BoundingBox(sheet);
        if (box == null) return image;
        var page = new PaperBox(box.Min.X * PaperMm, box.Min.Y * PaperMm, box.Max.X * PaperMm, box.Max.Y * PaperMm);
        bool Matches(double w, double h) => Math.Abs(page.Width - w) < .1 && Math.Abs(page.Height - h) < .1;
        if (!image.Contains(page) || !(Matches(width, height) || Matches(height, width))) return image;
        measured = true;
        return page;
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
            var extent = SheetImageBounds(sheet);
            using var image = new MemoryStream(paper.Contains(extent)
                ? ExportPng(sheet.Document, sheet, "layout", 960)
                : RenderRegion(sheet, "layout", extent, paper, 960));
            var gray = new FormatConvertedBitmap(BitmapFrame.Create(image, BitmapCreateOptions.None,
                BitmapCacheOption.OnLoad), System.Windows.Media.PixelFormats.Gray8, null, 0);
            int w = gray.PixelWidth, h = gray.PixelHeight;
            var pixels = new byte[w * h];
            gray.CopyPixels(pixels, w, 0);
            var cols = new int[w];
            var rows = new int[h];
            // Keep the longest uninterrupted stroke. Summing dark pixels
            // can join two aligned view titles or elevations into a false border.
            var vertical = new int[w];
            for (int y = 0; y < h; y++)
            {
                int horizontal = 0;
                for (int x = 0; x < w; x++)
                {
                    if (pixels[y * w + x] >= 202)
                    {
                        horizontal = vertical[x] = 0;
                        continue;
                    }
                    cols[x] = Math.Max(cols[x], ++vertical[x]);
                    rows[y] = Math.Max(rows[y], ++horizontal);
                }
            }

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
        internal bool Fixed => Item.Pinned || SavedPositionId(Item) != null;
        internal double? TitleLineLength => Label.HasValue && Item is Viewport vp &&
            vp.Document.GetElement(vp.GetTypeId())?.get_Parameter(BuiltInParameter.VIEWPORT_ATTR_SHOW_EXTENSION_LINE)?.AsInteger() == 1
                ? vp.LabelLineLength : null;
    }

    private static long? SavedPositionId(Element item)
    {
#if !REVIT2025
        if (item is Viewport vp && vp.get_Parameter(BuiltInParameter.VIEW_POSITION) is { } position)
            return IdValue(position.AsElementId());
#endif
        return null;
    }

    private static void CheckSheetMove(Element item, long? detach = null)
    {
        if (item.Pinned) throw new ArgumentException($"Placement {item.Id.Value} is pinned.");
        var saved = SavedPositionId(item);
        if (saved == null && detach == null) return;
        if (saved != detach)
            throw new ArgumentException(saved == null
                ? "This placement has no Saved Position. Omit detach_saved_position_id."
                : $"Placement {item.Id.Value} uses Saved Position {saved}. Leave it fixed or pass that ID as detach_saved_position_id only to release this view.");
#if !REVIT2025
        var vp = (Viewport)item;
        var doc = vp.Document;
        if (doc.GetElement(new ElementId(saved!.Value)) is not ViewPosition position ||
            position.GetPlacedViewportIdsForViewPosition().Any(id => id != vp.Id && (doc.GetElement(id) as Viewport)?.ViewId == vp.ViewId))
            throw new ArgumentException("Cannot release this assignment for just one viewport. Check its placements in Revit.");
        var assignment = vp.get_Parameter(BuiltInParameter.VIEW_POSITION);
        if (assignment.IsReadOnly || !assignment.Set(ElementId.InvalidElementId))
            throw new InvalidOperationException("Revit could not release this Saved Position.");
        doc.Regenerate();
        if (SavedPositionId(vp) != null)
            throw new InvalidOperationException("Revit retained the Saved Position.");
#endif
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

    private static void CheckCenter(SheetPlacement item, PaperBox expected)
    {
        double dx = item.Box.X - expected.X, dy = item.Box.Y - expected.Y;
        if (Math.Abs(dx) > .1 || Math.Abs(dy) > .1)
            throw new ArgumentException($"Placement {item.Id} is off by {dx:F2}, {dy:F2} mm. Check constraints and later steps moving this placement or its anchor.");
    }

    // The viewport type can suppress its label. Report the view's title
    // setting, not a claim that text was drawn on the sheet.
    private static string? SheetTitleOverride(Element? view) =>
        view?.get_Parameter(BuiltInParameter.VIEW_DESCRIPTION)?.AsString() is { Length: > 0 } title ? title : null;

    private static string? SheetTitle(Element? view) => SheetTitleOverride(view) ?? view?.Name;

    private static object SheetLayout(ViewSheet sheet, JsonElement args, Dictionary<long, PaperBox>? verify = null,
        SheetArea? measuredArea = null, (long Anchor, string Axis)? alignment = null, Dictionary<long, long>? released = null)
    {
        var doc = sheet.Document;
        using var collector = new FilteredElementCollector(doc);
        var blocks = sheet.IsPlaceholder ? [] : collector.OfCategory(BuiltInCategory.OST_TitleBlocks).OwnedByView(sheet.Id)
            .WhereElementIsNotElementType().Select(e => new { id = e.Id.Value, titleblock_id = e.GetTypeId().Value, name = e.Name }).ToArray();
        var items = SheetItems(sheet);
        var paper = Paper(sheet, out bool measured);
        // The sheet outline can stop at the paper edge even when a rotated
        // viewport or its label extends beyond it.
        bool? OutsidePaper(SheetPlacement item) => measured ? !paper.Contains(item.Extent) : null;
        bool outside = measured && (!paper.Contains(SheetImageBounds(sheet)) || items.Any(i => OutsidePaper(i) == true));
        var (frame, gap, source) = measuredArea ?? WorkingArea(sheet, paper, args);
        var conflicts = new List<string>();
        var changed = verify?.Keys.ToHashSet() ?? [];
        var anchor = alignment is { } edge
            ? items.FirstOrDefault(i => i.Id == edge.Anchor) ?? throw new ArgumentException($"Alignment anchor {edge.Anchor} is no longer on the sheet.")
            : null;
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (released?.ContainsKey(item.Id) == true && SavedPositionId(item.Item) != null)
                throw new ArgumentException($"Placement {item.Id} is still assigned to a Saved Position.");
            if (verify != null && verify.TryGetValue(item.Id, out var expected))
                CheckCenter(item, alignment is { } line ? AlignedBox(item.Box, anchor!.Box, line.Axis) : expected);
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
            sheet_collection = SheetCollectionInfo(sheet),
            placeholder = sheet.IsPlaceholder, title_blocks = blocks, width_mm = Round(paper.Width), height_mm = Round(paper.Height),
            paper_source = sheet.IsPlaceholder ? "placeholder" : measured ? "title_block" : "view_outline",
            paper_origin_ft = new[] { paper.Left / PaperMm, paper.Bottom / PaperMm, 0 },
            content_outside_paper = measured ? outside : (bool?)null,
            frame_mm = Bounds(frame), frame_source = source, gap_mm = gap, conflicts, affected_placements = changed.Order().ToArray(),
            placements = (from i in items
                let view = doc.GetElement(i.ViewId) as View
                select new
            {
                placement_id = i.Id, view_id = i.ViewId.Value, name = view?.Name,
                view_type = view?.ViewType.ToString(), scale = DrawingScale(view),
                title_on_sheet = i.Item is Viewport ? SheetTitle(view) : null,
                title_override = i.Item is Viewport ? SheetTitleOverride(view) : null,
                label_measured = i.Item is Viewport ? i.Label.HasValue : (bool?)null,
                label_line_length_mm = i.TitleLineLength is double length ? Round(Math.Abs(length) * PaperMm) : (double?)null,
                kind = i.Item is Viewport ? "viewport" : "schedule", pinned = i.Item.Pinned,
                saved_position_id = SavedPositionId(i.Item), rotation = (i.Item as Viewport)?.Rotation.ToString(),
                released_saved_position_id = released != null && released.TryGetValue(i.Id, out var saved) ? saved : (long?)null,
                segment_index = (i.Item as ScheduleSheetInstance)?.SegmentIndex,
                center_mm = new[] { Round(i.Box.X - paper.Left), Round(i.Box.Y - paper.Bottom) },
                bounds_mm = Bounds(i.Box), label_mm = i.Label is { } title ? Bounds(title) : null,
                outside_paper = OutsidePaper(i)
            }).ToArray(),
            note = (outside ? "The sheet outline or a placement extends past the title block. Check outside_paper and the PDF for cut-off content. "
                : !measured && !sheet.IsPlaceholder ? "Could not verify a single title block size. Coordinates use the view outline. Check the PDF. " : "") +
                "title_on_sheet is the title setting. A null label_mm means no label was measured. Check the PDF for printed text. Use explicit margins for custom title blocks."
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
            return current;
        }
        var view = ResolveView(ui, item, true);
        var doc = sheet.Document;
        bool split = item.TryGetProperty("segment_index", out var segment);
        if (view is ViewSchedule schedule)
        {
            if (item.TryGetProperty("detach_saved_position_id", out _))
                throw new ArgumentException("Schedules have no Saved Position. Omit detach_saved_position_id.");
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
        var sheet = op switch
        {
            "create_sheet" => NewSheet(doc, args),
            "update_sheet" => Required<ViewSheet>(doc, args, "sheet_id"),
            _ => TargetSheet(doc, args)
        };
        if (op == "update_sheet")
        {
            var typeId = SheetTitleBlock(doc, args);
            if (typeId == ElementId.InvalidElementId && !args.TryGetProperty("sheet_number", out _) && !args.TryGetProperty("sheet_name", out _))
                throw new ArgumentException("Provide sheet_name, sheet_number or a title block.");
            NameSheet(sheet, args);
            if (typeId != ElementId.InvalidElementId)
            {
                var block = AddSheetFrame(sheet, typeId);
                return new(() =>
                {
                    var page = Paper(sheet, out bool measured);
                    if (!block.IsValidObject || block.GetTypeId() != typeId || block.OwnerViewId != sheet.Id ||
                        !measured || Math.Abs(page.Left) > .1 || Math.Abs(page.Bottom) > .1)
                        throw new InvalidOperationException("Could not verify the new title block, its size and paper origin.");
                    return SheetLayout(sheet, args);
                }, ViewId: sheet.Id, ResultIds: [sheet.Id]);
            }
        }
        if (op is "update_sheet" or "create_sheet")
            return new(() => SheetLayout(sheet, args), ViewId: sheet.Id, ResultIds: [sheet.Id]);
        if (sheet.IsPlaceholder) throw new ArgumentException("A placeholder cannot host views.");
        bool batch = args.TryGetProperty("placements", out var list);
        if (batch && new[] { "view_id", "view_name", "center_mm", "segment_index", "detach_saved_position_id" }.Any(k => args.TryGetProperty(k, out _)))
            throw new ArgumentException("Use a single view or placements, not both.");
        var paper = Paper(sheet);
        var area = WorkingArea(sheet, paper, args);
        var (frame, gap, _) = area;
        if (frame.Width <= 0 || frame.Height <= 0) throw new ArgumentException("No working area. Select a titleblock_id from list_title_blocks or reduce the margins.");
        var existing = SheetItems(sheet);
        if (op == "move_viewport" && args.TryGetProperty("label_line_length_mm", out var length))
        {
            var id = ParseId(args.GetProperty("placement_id"));
            var original = existing.FirstOrDefault(p => p.Id == id);
            if (original?.Item is not Viewport vp)
                throw new ArgumentException("Use the placement_id of a viewport. Schedules have no viewport title line.");
            if (vp.Pinned) throw new ArgumentException($"Placement {original.Id} is pinned.");
            if (original.TitleLineLength is not double current)
                throw new ArgumentException("This viewport has no measured title or its type hides the extension line.");
            // Revit measures from the label origin. Preserve the current direction and anchor.
            var saved = SavedPositionId(vp);
            var offset = vp.LabelOffset;
            double desired = Math.CopySign(length.GetDouble() / PaperMm, current);
            vp.LabelLineLength = desired;
            return new(() =>
            {
                if (Math.Abs(vp.LabelLineLength - desired) * PaperMm > .01 ||
                    !vp.LabelOffset.IsAlmostEqualTo(offset) || SavedPositionId(vp) != saved)
                    throw new ArgumentException($"Revit did not retain the line length or position for placement {original.Id}.");
                return SheetLayout(sheet, args, new() { [original.Id] = original.Box }, area);
            }, ViewId: sheet.Id, ResultIds: [sheet.Id]);
        }
        bool reflow = Text(args, "arrange") == "reflow";
        bool hasSingleSpec = !batch && new[] { "view_id", "view_name", "placement_id" }.Any(k => args.TryGetProperty(k, out _));
        if (!hasSingleSpec && args.TryGetProperty("detach_saved_position_id", out _))
            throw new ArgumentException("Supply the view or placement to release from its Saved Position.");
        var pending = new Dictionary<long, (Element Item, JsonElement? Spec)>();
        if (reflow && !batch)
            foreach (var current in existing)
                if (!current.Fixed) pending.Add(current.Id, (current.Item, null));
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
                if (!current.Fixed && !pending.ContainsKey(current.Id))
                    pending.Add(current.Id, (current.Item, null));
        if (reflow && pending.Count == 0)
            throw new ArgumentException("No movable placements. Pinned items and Saved Positions stay fixed.");
        if (reflow && pending.Count > 40)
            throw new ArgumentException($"Sheet reflow supports at most 40 movable placements (found {pending.Count}). Pin fixed drawings or place with explicit center_mm.");
        token.ThrowIfCancellationRequested();
        doc.Regenerate();
        if (pending.Values.Select(x => x.Item).OfType<ScheduleSheetInstance>()
            .GroupBy(x => (x.ScheduleId, x.SegmentIndex)).Any(g => g.Count() > 1))
            throw new ArgumentException("Cannot place the same schedule segment twice.");
        // Revit can apply a view's assignment during viewport creation. Check
        // the actual placement after regeneration, before measuring or moving it.
        var released = new Dictionary<long, long>();
        foreach (var (item, spec) in pending.Values)
        {
            if (spec is not { } input) continue;
            if (input.TryGetProperty("detach_saved_position_id", out var release))
            {
                var id = ParseId(release);
                CheckSheetMove(item, id);
                released.Add(item.Id.Value, id);
            }
            else if (input.TryGetProperty("placement_id", out _)) CheckSheetMove(item);
        }
        var measured = pending.Values.Select(p => (Content: Measure(p.Item, sheet), Spec: p.Spec)).ToArray();
        // Revit places a view with an assigned Saved Position at that anchor
        // as soon as it creates the viewport. Keep it in the final checks.
        var occupied = existing.Where(p => !pending.ContainsKey(p.Id)).Select(p => p.Extent).ToList();
        var destinations = new Dictionary<long, PaperBox>();
        foreach (var (part, spec) in measured.Where(p => p.Content.Fixed))
        {
            string name = doc.GetElement(part.ViewId).Name;
            string reason = part.Item.Pinned ? "pinned" : $"at Saved Position {SavedPositionId(part.Item)}";
            var advice = part.Item.Pinned ? "" : " Only to release this view, pass the exact detach_saved_position_id.";
            if (spec is { } input && input.TryGetProperty("center_mm", out _))
                throw new ArgumentException($"'{name}' is {reason}. Omit center_mm to keep the assigned position.{advice}");
            if (!frame.Contains(part.Extent) || occupied.Any(b => b.Clashes(part.Extent, gap)))
                throw new ArgumentException($"'{name}' is {reason} and conflicts with another placement or the margins. Check the view position and sheet layout.{advice}");
            occupied.Add(part.Extent);
            destinations.Add(part.Id, part.Box);
        }
        measured = measured.Where(p => !destinations.ContainsKey(p.Content.Id)).ToArray();
        bool center = occupied.Count == 0 && measured.All(p => p.Spec is not { } s || !s.TryGetProperty("center_mm", out _));
        var extents = measured.Select(p => p.Content.Extent).ToArray();
        var layout = center ? (frame.Grid(extents, gap) ?? frame.Rows(extents, gap)) : null;
        var auto = layout == null ? null : measured.Select((p, i) => (p.Content.Id, Box: layout[i])).ToDictionary(p => p.Id, p => p.Box);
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
                if (frame.Fit(all, occupied, gap) is { } slot) all = slot;
                else
                {
                    // A centred drawing may leave two small gaps. Check the
                    // same packing algorithm before suggesting a scale change.
                    string advice = $"Check scale, crop and margins.{hint}";
                    if (!reflow && occupied.Count > 0 && !existing.Any(p => p.Fixed) &&
                        !pending.Values.Any(p => p.Item.Pinned || SavedPositionId(p.Item) != null))
                    {
                        var together = existing.Where(p => !pending.ContainsKey(p.Id)).Select(p => p.Extent).Concat(extents).ToArray();
                        if (together.Length <= 40 && (frame.Grid(together, gap) ?? frame.Rows(together, gap)) != null)
                            advice = "The drawings fit together. Use arrange=reflow to move existing drawings, or place them in one step with placements. Omit center_mm.";
                    }
                    throw new ArgumentException($"No free rectangle for {label} ({all.Width:F1} x {all.Height:F1} mm with title). {advice}");
                }
            }
            occupied.Add(all);
            destinations[part.Id] = box.Shift(all.Left - part.Extent.Left, all.Bottom - part.Extent.Bottom);
        }
        var union = occupied.Aggregate((a, b) => a.Union(b));
        foreach (var (part, _) in measured)
        {
            var target = destinations[part.Id];
            if (center && layout == null) destinations[part.Id] = target = target.Shift(frame.X - union.X, frame.Y - union.Y);
            MoveSheetPlacement(part, target);
        }
        return new(() => SheetLayout(sheet, args, destinations, area, released: released), ViewId: sheet.Id, ResultIds: [sheet.Id]);
    }
}
