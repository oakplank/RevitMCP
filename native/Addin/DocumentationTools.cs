using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // ---------- Revisions ----------

    private static Dictionary<string, object?> RevisionData(Revision revision, string? number) => new()
    {
        ["id"] = revision.Id.Value,
        ["sequence_number"] = revision.SequenceNumber,
        ["revision_number"] = number,
        ["date"] = revision.RevisionDate,
        ["description"] = revision.Description,
        ["issued"] = revision.Issued,
        ["issued_to"] = revision.IssuedTo,
        ["issued_by"] = revision.IssuedBy,
        ["visibility"] = revision.Visibility.ToString()
    };

    // RevisionNumber throws in projects that number each sheet independently.
    private static string? ProjectRevisionNumber(Revision revision, RevisionNumbering mode) =>
        mode == RevisionNumbering.PerProject ? revision.RevisionNumber : null;

    internal static object ListRevisions(Document doc, JsonElement args)
    {
        var mode = RevisionSettings.GetRevisionSettings(doc).RevisionNumbering;
        using var sheets = new FilteredElementCollector(doc);
        var all = sheets.OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => !s.IsTemplate && !s.IsPlaceholder);
        ViewSheet? sheet = null;
        if (args.TryGetProperty("sheet_id", out _))
            sheet = Required<ViewSheet>(doc, args, "sheet_id");
        else if (Text(args, "sheet_number") is { } number)
        {
            var found = all.Where(s => s.SheetNumber.Equals(number, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (found.Length != 1)
                throw new ArgumentException(found.Length == 0 ? $"No drawing sheet numbered '{number}'. Check list_sheets."
                    : $"Several sheets have number '{number}'. Use list_sheets to check the collection and pass sheet_id.");
            sheet = found[0];
        }
        if (sheet != null)
        {
            if (sheet.IsPlaceholder || sheet.IsTemplate)
                throw new ArgumentException($"Sheet {sheet.Id.Value} cannot schedule revisions.");
            var scheduled = sheet.GetAllRevisionIds().ToArray();
            var included = sheet.GetAdditionalRevisionIds().ToHashSet();
            var clouds = sheet.GetAllRevisionCloudIds().Select(doc.GetElement).OfType<RevisionCloud>().ToLookup(c => c.RevisionId);
            var page = Page(args, "revisions", scheduled, id =>
            {
                var row = RevisionData((Revision)doc.GetElement(id), sheet.GetRevisionNumberOnSheet(id));
                row["explicitly_included"] = included.Contains(id);
                row["cloud_count"] = clouds[id].Count();
                return row;
            });
            page["sheet_id"] = sheet.Id.Value;
            page["sheet_number"] = sheet.SheetNumber;
            page["sheet_name"] = sheet.Name;
            AddSheetCollection(page, sheet);
            using var tables = new FilteredElementCollector(doc);
            int count = tables.OfClass(typeof(ScheduleSheetInstance)).OwnedByView(sheet.Id)
                .Cast<ScheduleSheetInstance>().Count(i => i.IsTitleblockRevisionSchedule);
            page["title_block_revision_schedule_count"] = count;
            page["note"] = (count == 0 ? "No title block revision schedule found. " : "") +
                "Visibility applies to clouds and tags. cloud_count includes clouds outside the paper. Check the PDF for printed rows and clouds.";
            page["numbering"] = mode.ToString();
            return page;
        }

        using var collector = new FilteredElementCollector(doc);
        var revisions = collector.OfClass(typeof(Revision)).Cast<Revision>()
            .OrderBy(r => r.SequenceNumber).ThenBy(r => r.Id.Value).ToArray();
        var counts = new Dictionary<ElementId, int>();
        foreach (var drawing in all)
            foreach (var id in drawing.GetAllRevisionIds())
                counts[id] = counts.GetValueOrDefault(id) + 1;
        var result = Page(args, "revisions", revisions, r =>
        {
            var row = RevisionData(r, ProjectRevisionNumber(r, mode));
            row["sheet_count"] = counts.GetValueOrDefault(r.Id);
            return row;
        });
        result["numbering"] = mode.ToString();
        result["note"] = "sheet_count includes sheets without a title block revision schedule. Check the PDF for printed rows.";
        if (mode == RevisionNumbering.PerSheet)
            result["note"] = "Numbers depend on the sheet. Use sheet_id or sheet_number to read a sheet's revision schedule.";
        return result;
    }

    internal static BimResult EditRevisions(Document doc, string op, JsonElement args)
    {
        if (op == "create_revision") return CreateRevision(doc, args);
        if (op == "set_sheet_revisions") return SetSheetRevisions(doc, args);
        throw new ArgumentException("Unknown revision operation.");
    }

    private static BimResult CreateRevision(Document doc, JsonElement args)
    {
        string description = Nonblank(args, "description");
        string? date = args.TryGetProperty("date", out _) ? Text(args, "date") ?? "" : null;
        string? issuedTo = args.TryGetProperty("issued_to", out _) ? Text(args, "issued_to") ?? "" : null;
        string? issuedBy = args.TryGetProperty("issued_by", out _) ? Text(args, "issued_by") ?? "" : null;
        RevisionVisibility? visibility = args.TryGetProperty("visibility", out var flag)
            ? Enum.Parse<RevisionVisibility>(flag.GetString()!) : null;
        var revision = Revision.Create(doc) ?? throw new InvalidOperationException("Revit did not create the revision.");
        revision.Description = description;
        if (date != null) revision.RevisionDate = date;
        if (issuedTo != null) revision.IssuedTo = issuedTo;
        if (issuedBy != null) revision.IssuedBy = issuedBy;
        if (visibility != null) revision.Visibility = visibility.Value;
        doc.Regenerate();
        object Read()
        {
            if (doc.GetElement(revision.Id) is not Revision saved)
                throw new InvalidOperationException("Revit did not create the revision.");
            if (saved.Description != description || date != null && saved.RevisionDate != date ||
                issuedTo != null && saved.IssuedTo != issuedTo || issuedBy != null && saved.IssuedBy != issuedBy ||
                visibility != null && saved.Visibility != visibility.Value)
                throw new InvalidOperationException("Revit did not retain all revision fields.");
            var mode = RevisionSettings.GetRevisionSettings(doc).RevisionNumbering;
            var row = RevisionData(saved, ProjectRevisionNumber(saved, mode));
            row["sheet_count"] = 0;
            return new { status = "success", numbering = mode.ToString(), revision = row };
        }
        return new(Read, ResultIds: [revision.Id]);
    }

    private sealed record RevisionSheetChange(ViewSheet Sheet, ElementId[] Previous, ElementId[] Expected,
        Dictionary<long, string?> PreviousNumbers);

    private static Dictionary<long, string?> SheetRevisionNumbers(ViewSheet sheet) =>
        sheet.GetAllRevisionIds().ToDictionary(id => id.Value, id => (string?)sheet.GetRevisionNumberOnSheet(id));

    private static BimResult SetSheetRevisions(Document doc, JsonElement args)
    {
        string mode = Text(args, "mode") ?? throw new ArgumentException("Supply mode.");
        if (mode is not ("add" or "remove" or "replace"))
            throw new ArgumentException("mode must be add, remove or replace.");
        var sheetIds = Ids(args, "sheet_ids");
        if (sheetIds.Length == 0) throw new ArgumentException("Supply at least one sheet_id.");
        if (sheetIds.Distinct().Count() != sheetIds.Length) throw new ArgumentException("Choose distinct sheet_ids.");
        var revisionIds = Ids(args, "revision_ids");
        if (revisionIds.Distinct().Count() != revisionIds.Length) throw new ArgumentException("Choose distinct revision_ids.");
        foreach (var id in revisionIds)
            if (doc.GetElement(new ElementId(id)) is not Revision)
                throw new ArgumentException($"Element {id} is not a Revision.");
        var changes = new List<RevisionSheetChange>();
        var targets = new List<ViewSheet>();
        foreach (var sheetId in sheetIds)
        {
            if (doc.GetElement(new ElementId(sheetId)) is not ViewSheet sheet)
                throw new ArgumentException($"Element {sheetId} is not a sheet.");
            if (sheet.IsPlaceholder) throw new ArgumentException($"Sheet {sheetId} is a placeholder and cannot schedule revisions.");
            if (sheet.IsTemplate) throw new ArgumentException($"Sheet {sheetId} is a template.");
            var previous = sheet.GetAdditionalRevisionIds().ToArray();
            var wanted = revisionIds.Select(id => new ElementId(id)).ToArray();
            ElementId[] expected = mode switch
            {
                "replace" => wanted,
                "add" => previous.Concat(wanted.Where(id => !previous.Any(p => p.Value == id.Value))).ToArray(),
                _ => previous.Where(p => !wanted.Any(id => id.Value == p.Value)).ToArray()
            };
            changes.Add(new(sheet, previous, expected, SheetRevisionNumbers(sheet)));
            targets.Add(sheet);
        }
        foreach (var change in changes)
            change.Sheet.SetAdditionalRevisionIds(change.Expected);
        doc.Regenerate();
        object Read()
        {
            var rows = changes.Select(change =>
            {
                var actual = change.Sheet.GetAdditionalRevisionIds().ToArray();
                var actualIds = actual.Select(id => id.Value).Order().ToArray();
                var expectedIds = change.Expected.Select(id => id.Value).Order().ToArray();
                if (!actualIds.SequenceEqual(expectedIds))
                    throw new InvalidOperationException($"Sheet {change.Sheet.SheetNumber} did not retain its additional revisions.");
                foreach (var id in actual)
                    if (doc.GetElement(id) is not Revision)
                        throw new InvalidOperationException("A revision disappeared during readback.");
                // A cloud can keep a revision on the sheet after an explicit removal.
                var numbers = SheetRevisionNumbers(change.Sheet);
                var scheduled = numbers.Keys.ToArray();
                var renumbered = scheduled.Where(id =>
                    change.PreviousNumbers.TryGetValue(id, out string? old) && old != numbers[id]).ToArray();
                var retained = mode switch
                {
                    "replace" => scheduled.Except(actualIds).ToArray(),
                    "remove" => scheduled.Intersect(revisionIds).ToArray(),
                    _ => Array.Empty<long>()
                };
                return new
                {
                    sheet_id = change.Sheet.Id.Value, sheet_number = change.Sheet.SheetNumber,
                    sheet_name = change.Sheet.Name, sheet_collection = SheetCollectionInfo(change.Sheet),
                    previous_revision_numbers = change.PreviousNumbers, revision_numbers = numbers,
                    renumbered_revision_ids = renumbered,
                    previous_revision_ids = change.Previous.Select(id => id.Value).Order().ToArray(),
                    revision_ids = actualIds, scheduled_revision_ids = scheduled, retained_by_cloud_ids = retained
                };
            }).ToArray();
            return new { status = "success", mode, count = rows.Length, sheets = rows,
                numbering = RevisionSettings.GetRevisionSettings(doc).RevisionNumbering.ToString(),
                renumbered_revision_count = rows.Sum(row => row.renumbered_revision_ids.Length),
                retained_by_cloud_count = rows.Sum(row => row.retained_by_cloud_ids.Length) };
        }
        return new(Read, ViewId: targets.Count == 1 ? targets[0].Id : null, ResultIds: targets.Select(s => s.Id).ToArray());
    }

    // ---------- Sheet composition ----------

    private sealed record PlacementRef(long Id, string Kind, ViewSheet Sheet, ElementId ViewId, bool IsViewport);

    private static PlacementRef PlacementAt(Document doc, long id, bool anchor = false)
    {
        var element = doc.GetElement(new ElementId(id)) ?? throw new ArgumentException($"Placement {id} was not found.");
        if (element is Viewport viewport)
        {
            if (doc.GetElement(viewport.OwnerViewId) is not ViewSheet sheet)
                throw new ArgumentException($"Viewport {id} is not on a sheet.");
            if (doc.GetElement(viewport.ViewId) is not View)
                throw new InvalidOperationException($"Viewport {id} refers to a missing view.");
            if (viewport.Pinned && !anchor) throw new ArgumentException($"Placement {id} is pinned.");
            return new(id, "viewport", sheet, viewport.ViewId, true);
        }
        if (element is ScheduleSheetInstance schedule)
        {
            if (schedule.IsTitleblockRevisionSchedule)
                throw new ArgumentException($"Schedule placement {id} belongs to a title block and cannot be moved.");
            if (doc.GetElement(schedule.OwnerViewId) is not ViewSheet sheet)
                throw new ArgumentException($"Schedule placement {id} is not on a sheet.");
            if (doc.GetElement(schedule.ScheduleId) is not ViewSchedule)
                throw new InvalidOperationException($"Schedule placement {id} refers to a missing schedule.");
            if (schedule.Pinned && !anchor) throw new ArgumentException($"Placement {id} is pinned.");
            return new(id, "schedule", sheet, schedule.ScheduleId, false);
        }
        throw new ArgumentException($"Element {id} is not a viewport or schedule placement.");
    }

    internal static BimResult EditSheetComposition(UIDocument ui, string op, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        return op switch
        {
            "remove_view_from_sheet" => RemoveSheetPlacements(doc, args, token),
            "align_viewports" => AlignViewports(doc, args, token),
            _ => throw new ArgumentException("Unknown sheet composition operation.")
        };
    }

    private static BimResult RemoveSheetPlacements(Document doc, JsonElement args, CancellationToken token)
    {
        var ids = Ids(args, "placement_ids");
        if (ids.Length == 0) throw new ArgumentException("Supply at least one placement_id.");
        if (ids.Distinct().Count() != ids.Length) throw new ArgumentException("Choose distinct placement_ids.");
        var placements = ids.Select(id => PlacementAt(doc, id)).ToArray();
        var removed = new HashSet<ElementId>();
        foreach (var placement in placements)
        {
            token.ThrowIfCancellationRequested();
            foreach (var deleted in doc.Delete(new ElementId(placement.Id))) removed.Add(deleted);
        }
        doc.Regenerate();
        var underlying = placements.Select(p => p.ViewId.Value).ToHashSet();
        object Read()
        {
            var rows = new List<object>();
            foreach (var placement in placements)
            {
                if (doc.GetElement(new ElementId(placement.Id)) != null)
                    throw new InvalidOperationException($"Placement {placement.Id} still exists after removal.");
                var view = doc.GetElement(placement.ViewId);
                if (view == null || (placement.IsViewport ? view is not View : view is not ViewSchedule))
                    throw new InvalidOperationException(
                        $"Removing placement {placement.Id} did not leave its underlying {placement.Kind} {placement.ViewId.Value} intact.");
                if (placement.IsViewport && placement.Sheet.GetAllViewports().Any(id => id.Value == placement.Id))
                    throw new InvalidOperationException($"Viewport {placement.Id} is still listed on sheet {placement.Sheet.SheetNumber}.");
                if (!placement.IsViewport)
                {
                    using var schedules = new FilteredElementCollector(doc);
                    if (schedules.OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
                        .Any(s => s.Id.Value == placement.Id))
                        throw new InvalidOperationException($"Schedule placement {placement.Id} still exists on sheet {placement.Sheet.SheetNumber}.");
                }
                rows.Add(new
                {
                    placement_id = placement.Id, sheet_id = placement.Sheet.Id.Value,
                    sheet_number = placement.Sheet.SheetNumber, kind = placement.Kind,
                    view_id = placement.ViewId.Value, view_name = view.Name
                });
            }
            return new
            {
                status = "success", removed = rows.ToArray(),
                deleted_ids = removed.Select(id => id.Value).Order().ToArray()
            };
        }
        return new(Read, ViewId: placements.Select(p => p.Sheet.Id).Distinct().Count() == 1 ? placements[0].Sheet.Id : null,
            AllowedDeletes: removed, ResultIds: placements.Select(p => new ElementId(p.Id)).ToArray(),
            CheckDeleted: deleted => deleted.Any(id => underlying.Contains(id))
                ? "Revit also deleted an underlying view or schedule." : null);
    }

    private static PaperBox AlignedBox(PaperBox box, PaperBox anchor, string axis) => axis switch
    {
        "left" => box.Shift(anchor.Left - box.Left, 0),
        "right" => box.Shift(anchor.Right - box.Right, 0),
        "top" => box.Shift(0, anchor.Top - box.Top),
        "bottom" => box.Shift(0, anchor.Bottom - box.Bottom),
        "center_x" => box.Shift(anchor.X - box.X, 0),
        "center_y" => box.Shift(0, anchor.Y - box.Y),
        _ => throw new ArgumentException("axis must be left, right, top, bottom, center_x or center_y.")
    };

    private static void MoveSheetPlacement(SheetPlacement placement, PaperBox target)
    {
        double dx = target.X - placement.Box.X;
        double dy = target.Y - placement.Box.Y;
        if (Math.Abs(dx) < .01 && Math.Abs(dy) < .01) return;
        CheckSheetMove(placement.Item);
        if (placement.Item is Viewport viewport)
            viewport.SetBoxCenter(viewport.GetBoxCenter() + new XYZ(dx / PaperMm, dy / PaperMm, 0));
        else if (placement.Item is ScheduleSheetInstance schedule)
            schedule.Point += new XYZ(dx / PaperMm, dy / PaperMm, 0);
        else
            throw new InvalidOperationException("Unsupported sheet placement.");
    }

    private static BimResult AlignViewports(Document doc, JsonElement args, CancellationToken token)
    {
        string mode = Text(args, "mode") ?? throw new ArgumentException("Supply mode.");
        if (mode is not ("align_on_sheet" or "match_across_sheets"))
            throw new ArgumentException("mode must be align_on_sheet or match_across_sheets.");
        var anchorId = ParseId(args.GetProperty("anchor_placement_id"));
        var targetIds = Ids(args, "placement_ids");
        if (targetIds.Length == 0) throw new ArgumentException("Supply at least one placement_id.");
        if (targetIds.Distinct().Count() != targetIds.Length) throw new ArgumentException("Choose distinct placement_ids.");
        var anchorRef = PlacementAt(doc, anchorId, anchor: true);
        if (anchorRef.Sheet.IsPlaceholder)
            throw new ArgumentException($"Sheet {anchorRef.Sheet.SheetNumber} is a placeholder and has no placements to align.");
        var targetRefs = targetIds.Where(id => id != anchorId).Select(id => PlacementAt(doc, id)).ToArray();
        if (targetRefs.Length == 0)
            throw new ArgumentException("Choose at least one placement other than the anchor to align.");

        if (mode == "align_on_sheet")
        {
            if (!args.TryGetProperty("axis", out var axisValue))
                throw new ArgumentException("align_on_sheet requires axis.");
            string axis = axisValue.GetString() ?? "";
            if (axis is not ("left" or "right" or "top" or "bottom" or "center_x" or "center_y"))
                throw new ArgumentException("axis must be left, right, top, bottom, center_x or center_y.");
            if (targetRefs.Any(t => t.Sheet.Id != anchorRef.Sheet.Id))
                throw new ArgumentException("align_on_sheet requires the anchor and all placements on the same sheet.");
            var sheet = anchorRef.Sheet;
            var paper = Paper(sheet);
            var area = WorkingArea(sheet, paper, args);
            if (area.Frame.Width <= 0 || area.Frame.Height <= 0)
                throw new ArgumentException("No working area. Supply margins_mm or use a sheet with a printable frame.");
            doc.Regenerate();
            var items = SheetItems(sheet).ToDictionary(i => i.Id);
            if (!items.TryGetValue(anchorId, out var anchor))
                throw new ArgumentException($"Placement {anchorId} is not on sheet {sheet.SheetNumber}.");
            var verify = new Dictionary<long, PaperBox>();
            var moves = new List<(SheetPlacement Placement, PaperBox Target)>();
            foreach (var target in targetRefs)
            {
                token.ThrowIfCancellationRequested();
                if (!items.TryGetValue(target.Id, out var placement))
                    throw new ArgumentException($"Placement {target.Id} is not on sheet {sheet.SheetNumber}.");
                var desired = AlignedBox(placement.Box, anchor.Box, axis);
                verify[placement.Id] = desired;
                moves.Add((placement, desired));
            }
            foreach (var (placement, desired) in moves) MoveSheetPlacement(placement, desired);
            doc.Regenerate();
            // Check the whole move now. At the end, check the requested alignment
            // against its anchor so a second step may align the other axis.
            foreach (var (placement, desired) in moves) CheckCenter(Measure(placement.Item, sheet), desired);
            return new(() => SheetLayout(sheet, args, verify, area, (anchorId, axis)), ViewId: sheet.Id, ResultIds: [sheet.Id]);
        }

        if (args.TryGetProperty("axis", out _))
            throw new ArgumentException("match_across_sheets must omit axis.");
        var anchorPaper = Paper(anchorRef.Sheet);
        var anchorItem = SheetItems(anchorRef.Sheet).FirstOrDefault(i => i.Id == anchorId)
            ?? throw new ArgumentException($"Placement {anchorId} is not on sheet {anchorRef.Sheet.SheetNumber}.");
        double anchorOffsetX = anchorItem.Box.X - anchorPaper.Left;
        double anchorOffsetY = anchorItem.Box.Y - anchorPaper.Bottom;
        var groups = new Dictionary<long, (ViewSheet Sheet, PaperBox Paper, SheetArea Area,
            Dictionary<long, PaperBox> Verify, List<(SheetPlacement Placement, PaperBox Target)> Moves)>();
        foreach (var target in targetRefs)
        {
            token.ThrowIfCancellationRequested();
            var sheet = target.Sheet;
            if (sheet.IsPlaceholder)
                throw new ArgumentException($"Sheet {sheet.SheetNumber} is a placeholder and cannot host placements.");
            if (!groups.TryGetValue(sheet.Id.Value, out var group))
            {
                var paper = Paper(sheet);
                var area = WorkingArea(sheet, paper, args);
                if (area.Frame.Width <= 0 || area.Frame.Height <= 0)
                    throw new ArgumentException($"No working area on sheet {sheet.SheetNumber}. Supply margins_mm or use a printable frame.");
                group = (sheet, paper, area, new(), new());
                groups.Add(sheet.Id.Value, group);
            }
            var items = SheetItems(sheet).ToDictionary(i => i.Id);
            if (!items.TryGetValue(target.Id, out var placement))
                throw new ArgumentException($"Placement {target.Id} is not on sheet {sheet.SheetNumber}.");
            double centerX = group.Paper.Left + anchorOffsetX;
            double centerY = group.Paper.Bottom + anchorOffsetY;
            var desired = placement.Box.Shift(centerX - placement.Box.X, centerY - placement.Box.Y);
            group.Verify[placement.Id] = desired;
            group.Moves.Add((placement, desired));
        }
        foreach (var group in groups.Values)
            foreach (var (placement, desired) in group.Moves)
                MoveSheetPlacement(placement, desired);
        doc.Regenerate();
        object Read()
        {
            if (!anchorItem.Item.IsValidObject)
                throw new InvalidOperationException($"Alignment anchor {anchorId} was removed.");
            CheckCenter(Measure(anchorItem.Item, anchorRef.Sheet), anchorItem.Box);
            var sheets = groups.Values.Select(g => SheetLayout(g.Sheet, args, g.Verify, g.Area)).ToArray();
            return new
            {
                status = "success", mode, anchor_placement_id = anchorId,
                anchor_center_mm = new[] { Math.Round(anchorOffsetX, 3), Math.Round(anchorOffsetY, 3) },
                sheet_count = sheets.Length, sheets
            };
        }
        var sheetIds = groups.Keys.Select(id => new ElementId(id)).ToArray();
        return new(Read, ViewId: sheetIds.Length == 1 ? sheetIds[0] : anchorRef.Sheet.Id, ResultIds: sheetIds);
    }

    // ---------- Detail annotations ----------

    internal static BimResult EditDetailAnnotation(UIDocument ui, string op, JsonElement args, CancellationToken token) => op switch
    {
        "create_revision_cloud" => CreateRevisionCloud(ui, args, token),
        "create_filled_region" => CreateFilledRegion(ui, args, token),
        "place_detail_components" => PlaceDetailComponents(ui, args, token),
        "create_spot_dimension" => CreateSpotDimension(ui, args, token),
        _ => throw new ArgumentException("Unknown detail annotation operation.")
    };

    private static void SetTextParameter(Element element, BuiltInParameter key, string value, string label)
    {
        var parameter = element.get_Parameter(key);
        if (parameter == null || parameter.IsReadOnly || !parameter.Set(value))
            throw new ArgumentException($"Cannot set {label} on {element.Id.Value}.");
    }

    private static double ViewSignedArea(View view, IReadOnlyList<XYZ> points)
    {
        double sum = 0;
        for (int i = 0; i < points.Count; i++)
        {
            var a = points[i];
            var b = points[(i + 1) % points.Count];
            double ax = a.DotProduct(view.RightDirection), ay = a.DotProduct(view.UpDirection);
            double bx = b.DotProduct(view.RightDirection), by = b.DotProduct(view.UpDirection);
            sum += ax * by - bx * ay;
        }
        return sum / 2;
    }

    private static List<XYZ> DetailLoop(View view, JsonElement raw, double tolerance, bool clockwise)
    {
        var points = new List<XYZ>();
        foreach (var item in raw.EnumerateArray())
        {
            var point = InView(view, Vector(item));
            if (points.Count == 0 || points[^1].DistanceTo(point) > tolerance) points.Add(point);
        }
        if (points.Count > 1 && points[0].DistanceTo(points[^1]) <= tolerance)
            points.RemoveAt(points.Count - 1);
        if (points.Count < 3) throw new ArgumentException("A closed polygon needs at least 3 distinct points.");
        for (int i = 0; i < points.Count; i++)
            if (points[i].DistanceTo(points[(i + 1) % points.Count]) <= tolerance)
                throw new ArgumentException("Polygon segments must be longer than the view's short-curve tolerance.");
        double area = ViewSignedArea(view, points);
        if (Math.Abs(area) <= tolerance * tolerance)
            throw new ArgumentException("The polygon has zero area in the target view plane.");
        if ((area > 0) == clockwise) points.Reverse();
        return points;
    }

    private static CurveLoop DetailCurveLoop(IReadOnlyList<XYZ> points)
    {
        var loop = new CurveLoop();
        for (int i = 0; i < points.Count; i++)
            loop.Append(Line.CreateBound(points[i], points[(i + 1) % points.Count]));
        return loop;
    }

    private static BimResult CreateRevisionCloud(UIDocument ui, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        var view = ResolveView(ui, args);
        if (view is View3D or ViewSchedule)
            throw new ArgumentException("Revision clouds need a graphical view or sheet, not a 3D or schedule view.");
        var revision = Required<Revision>(doc, args, "revision_id");
        if (revision.Issued)
            throw new ArgumentException($"Revision {revision.Id.Value} is issued. Revision clouds require an unissued revision.");
        double tolerance = doc.Application.ShortCurveTolerance;
        var points = DetailLoop(view, args.GetProperty("points_ft"), tolerance, clockwise: true);
        var curves = new List<Curve>();
        for (int i = 0; i < points.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            curves.Add(Line.CreateBound(points[i], points[(i + 1) % points.Count]));
        }
        if (view is not ViewSheet && Flag(args, "allow_off_sheet"))
            throw new ArgumentException("allow_off_sheet applies only to a revision cloud on a sheet.");
        string? scopeBlock = null;
        var cloud = RevisionCloud.Create(doc, view, revision.Id, curves);
        if (cloud == null) throw new ArgumentException("Revit did not create a revision cloud for these points.");
        string? comments = Text(args, "comments");
        if (comments != null) SetTextParameter(cloud, BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS, comments, "comments");
        string? mark = Text(args, "mark");
        if (mark != null) SetTextParameter(cloud, BuiltInParameter.ALL_MODEL_MARK, mark, "mark");
        doc.Regenerate();
        object Read()
        {
            if (doc.GetElement(cloud.Id) is not RevisionCloud saved)
                throw new InvalidOperationException("Revit did not retain the revision cloud.");
            if (saved.RevisionId != revision.Id)
                throw new InvalidOperationException("Revision cloud is attached to a different revision.");
            if (comments != null && saved.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() != comments)
                throw new InvalidOperationException("Revision cloud comments were not retained.");
            if (mark != null && saved.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() != mark)
                throw new InvalidOperationException("Revision cloud mark was not retained.");
            var sketch = saved.GetSketchCurves();
            if (sketch == null || sketch.Count == 0)
                throw new InvalidOperationException("Revision cloud has no sketch curves.");
            VerifyViewItems(view, new List<Element> { saved });
            var mode = RevisionSettings.GetRevisionSettings(doc).RevisionNumbering;
            bool? outside = null;
            if (view is ViewSheet drawing)
            {
                var page = Paper(drawing, out bool measured);
                using var box = saved.get_BoundingBox(drawing);
                if (measured && box != null)
                {
                    outside = !page.Contains(new(box.Min.X * PaperMm, box.Min.Y * PaperMm,
                        box.Max.X * PaperMm, box.Max.Y * PaperMm));
                    if (outside.Value && !Flag(args, "allow_off_sheet"))
                        scopeBlock = "This cloud extends outside the title block. It can add a revision without printing the cloud. " +
                            "Check paper_origin_ft and dimensions in get_sheet_layout. To list a revision without drawing a cloud, use set_sheet_revisions.";
                }
            }
            return new
            {
                view_id = view.Id.Value, numbering = mode.ToString(), cloud_outside_paper = outside,
                revision_cloud = new
                {
                    id = saved.Id.Value, revision_id = saved.RevisionId.Value,
                    revision_number = view is ViewSheet sheet && sheet.GetAllRevisionIds().Contains(revision.Id)
                        ? sheet.GetRevisionNumberOnSheet(revision.Id) : ProjectRevisionNumber(revision, mode),
                    curve_count = sketch.Count,
                    comments = saved.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString(),
                    mark = saved.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString()
                }
            };
        }
        return new(Read, ViewId: view.Id, ResultIds: [cloud.Id], CheckScope: () => scopeBlock);
    }

    private static BimResult CreateFilledRegion(UIDocument ui, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        var view = ResolveView(ui, args);
        var type = Required<FilledRegionType>(doc, args, "filled_region_type_id");
        if (view is View3D or ViewSchedule)
            throw new ArgumentException("Filled regions need a 2D graphical view or sheet, not a 3D or schedule view.");
        double tolerance = doc.Application.ShortCurveTolerance;
        var outer = DetailLoop(view, args.GetProperty("boundary_ft"), tolerance, clockwise: false);
        var loops = new List<CurveLoop> { DetailCurveLoop(outer) };
        if (args.TryGetProperty("holes_ft", out var holes))
        {
            foreach (var hole in holes.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                var points = DetailLoop(view, hole, tolerance, clockwise: true);
                loops.Add(DetailCurveLoop(points));
            }
        }
        var region = FilledRegion.Create(doc, type.Id, view.Id, loops);
        if (region == null) throw new ArgumentException("Revit did not create a filled region for these boundaries.");
        doc.Regenerate();
        object Read()
        {
            if (doc.GetElement(region.Id) is not FilledRegion saved)
                throw new InvalidOperationException("Revit did not retain the filled region.");
            if (saved.GetTypeId() != type.Id)
                throw new InvalidOperationException("Filled region has a different type.");
            var boundaries = saved.GetBoundaries();
            if (boundaries == null || boundaries.Count != loops.Count)
                throw new InvalidOperationException($"Filled region has {boundaries?.Count ?? 0} boundaries; expected {loops.Count}.");
            VerifyViewItems(view, new List<Element> { saved });
            return new
            {
                view_id = view.Id.Value,
                filled_region = new
                {
                    id = saved.Id.Value, type_id = saved.GetTypeId().Value, type_name = type.Name,
                    is_masking = type.IsMasking, is_masking_region = saved.IsMasking, boundary_count = boundaries.Count
                }
            };
        }
        return new(Read, ViewId: view.Id, ResultIds: [region.Id]);
    }

    private static BimResult PlaceDetailComponents(UIDocument ui, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        var view = ResolveView(ui, args);
        if (view is View3D or ViewSchedule)
            throw new ArgumentException("Detail components require a 2D graphical view or drafting view.");
        var type = Required<FamilySymbol>(doc, args, "type_id");
        var category = Category.GetCategory(doc, BuiltInCategory.OST_DetailComponents);
        if (category == null || type.Category?.Id != category.Id)
            throw new ArgumentException($"Type {type.Id.Value} is not a loaded OST_DetailComponents family symbol.");
        if (type.Family.FamilyPlacementType != FamilyPlacementType.ViewBased)
            throw new ArgumentException($"Family type {type.Id.Value} is not view-based and cannot be placed as a detail component.");
        if (!type.IsActive)
        {
            type.Activate();
            doc.Regenerate();
        }
        var normal = view.RightDirection.CrossProduct(view.UpDirection);
        if (normal.IsZeroLength())
            throw new ArgumentException($"View '{view.Name}' has no usable view plane.");
        var expected = new List<(FamilyInstance Item, XYZ Point, double Rotation, bool Rotated)>();
        foreach (var row in args.GetProperty("placements").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var point = InView(view, Vector(row.GetProperty("point_ft")));
            bool rotated = row.TryGetProperty("rotation_degrees", out var rotation);
            double degrees = rotated ? rotation.GetDouble() : 0;
            var item = doc.Create.NewFamilyInstance(point, type, view)
                ?? throw new InvalidOperationException("Revit did not create the detail component instance.");
            if (degrees != 0)
                ElementTransformUtils.RotateElement(doc, item.Id, Line.CreateUnbound(point, normal), degrees * Math.PI / 180);
            expected.Add((item, point, degrees, rotated));
        }
        doc.Regenerate();
        object Read()
        {
            VerifyViewItems(view, expected.Select(e => (Element)e.Item).ToList());
            var rows = expected.Select(entry =>
            {
                var item = entry.Item;
                if (item.GetTypeId() != type.Id)
                    throw new InvalidOperationException($"Detail component {item.Id.Value} has a different type.");
                if (item.OwnerViewId != ElementId.InvalidElementId && item.OwnerViewId != view.Id && item.OwnerViewId != view.GetPrimaryViewId())
                    throw new InvalidOperationException($"Detail component {item.Id.Value} belongs to another view.");
                if (item.Location is not LocationPoint location)
                    throw new InvalidOperationException($"Detail component {item.Id.Value} has no location point.");
                // Floor plans place 2D detail items on the cut-plane Z rather than level Z; check in-view-plane position.
                CheckDistance($"Detail component {item.Id.Value} position", InView(view, location.Point).DistanceTo(entry.Point), 0);
                if (entry.Rotated)
                {
                    double diff = location.Rotation - entry.Rotation * Math.PI / 180;
                    diff = Math.Atan2(Math.Sin(diff), Math.Cos(diff));
                    if (Math.Abs(diff) > 1e-3)
                        throw new InvalidOperationException($"Detail component {item.Id.Value} rotation did not match.");
                }
                return new
                {
                    element_id = item.Id.Value, type_id = item.GetTypeId().Value, family = type.FamilyName,
                    name = TypeName(type), point_ft = Point(location.Point),
                    rotation_degrees = location.Rotation * 180 / Math.PI
                };
            }).ToArray();
            return new { view_id = view.Id.Value, count = rows.Length, components = rows };
        }
        return new(Read, ViewId: view.Id, ResultIds: expected.Select(e => e.Item.Id).ToArray());
    }

    private static BimResult CreateSpotDimension(UIDocument ui, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        var view = ResolveView(ui, args);
        if (view is View3D or ViewSheet or ViewDrafting or ViewSchedule)
            throw new ArgumentException("Spot dimensions require a model view with a model reference.");
        string kind = Text(args, "kind") ?? throw new ArgumentException("Supply kind.");
        if (kind is not ("elevation" or "coordinate"))
            throw new ArgumentException("kind must be elevation or coordinate.");
        string key = args.GetProperty("stable_reference").GetString() ?? throw new ArgumentException("Supply stable_reference.");
        var reference = Reference.ParseFromStableRepresentation(doc, key)
            ?? throw new ArgumentException("Invalid stable_reference. Use get_geometry_references.");
        if (doc.GetElement(reference.ElementId) == null || reference.LinkedElementId != ElementId.InvalidElementId)
            throw new ArgumentException("Use a current local stable_reference from get_geometry_references.");
        var origin = Vector(args.GetProperty("origin_ft"));
        var bend = InView(view, Vector(args.GetProperty("bend_ft")));
        var end = InView(view, Vector(args.GetProperty("end_ft")));
        bool hasLeader = Flag(args, "has_leader");
        bool? hasShoulder = args.TryGetProperty("has_shoulder", out var shoulderFlag) ? shoulderFlag.GetBoolean() : null;
        if (hasShoulder == true && !hasLeader)
            throw new ArgumentException("has_shoulder requires has_leader=true.");
        var style = kind == "elevation" ? DimensionStyleType.SpotElevation : DimensionStyleType.SpotCoordinate;
        SpotDimensionType? type = null;
        if (args.TryGetProperty("type_id", out _))
        {
            type = Required<SpotDimensionType>(doc, args, "type_id");
            if (type.StyleType != style)
                throw new ArgumentException($"Type {type.Id.Value} is not a {kind} SpotDimensionType.");
        }
        var created = kind == "elevation"
            ? doc.Create.NewSpotElevation(view, reference, origin, bend, end, origin, hasLeader)
            : doc.Create.NewSpotCoordinate(view, reference, origin, bend, end, origin, hasLeader);
        if (created == null)
            throw new ArgumentException("Revit could not create the spot dimension from this reference and points.");
        SpotDimension spot = created;
        if (type != null && spot.GetTypeId() != type.Id)
        {
            var changed = spot.ChangeTypeId(type.Id);
            if (changed != null && changed != ElementId.InvalidElementId && changed != spot.Id)
                spot = doc.GetElement(changed) as SpotDimension
                    ?? throw new InvalidOperationException("Revit replaced the spot dimension with an unsupported element.");
        }
        if (hasLeader && hasShoulder.HasValue) spot.LeaderHasShoulder = hasShoulder.Value;
        doc.Regenerate();
        object Read()
        {
            if (doc.GetElement(spot.Id) is not SpotDimension saved)
                throw new InvalidOperationException("Revit did not retain the spot dimension.");
            if (saved.SpotDimensionType.StyleType != style)
                throw new InvalidOperationException($"Spot dimension is not a {kind} dimension.");
            if (type != null && saved.GetTypeId() != type.Id)
                throw new InvalidOperationException("Spot dimension type was not retained.");
            if (saved.HasLeader != hasLeader)
                throw new InvalidOperationException("Spot dimension leader setting was not retained.");
            bool shoulder = saved.HasLeader && saved.LeaderHasShoulder;
            if (hasLeader && hasShoulder.HasValue && shoulder != hasShoulder.Value)
                throw new InvalidOperationException("Spot dimension shoulder setting was not retained.");
            VerifyViewItems(view, new List<Element> { saved });
            return new
            {
                view_id = view.Id.Value,
                spot_dimension = new
                {
                    id = saved.Id.Value, kind, type_id = IdValue(saved.GetTypeId()),
                    type_name = TypeName(saved.SpotDimensionType), has_leader = saved.HasLeader,
                    has_shoulder = shoulder, display = saved.ValueString
                }
            };
        }
        return new(Read, ViewId: view.Id, ResultIds: [spot.Id]);
    }

    // ---------- Detail type reads ----------

    internal static object ListDetailTypes(Document doc, JsonElement args)
    {
        string? kind = Text(args, "kind");
        if (kind == "all") kind = null;
        string? name = Text(args, "name_contains");
        var detailCategory = Category.GetCategory(doc, BuiltInCategory.OST_DetailComponents)?.Id;
        var types = new List<(Element Item, string Kind, string? Family)>();
        using var collector = new FilteredElementCollector(doc);
        foreach (var type in collector.WhereElementIsElementType().OfType<ElementType>())
        {
            string? key = type switch
            {
                FilledRegionType => "filled_region",
                SpotDimensionType => "spot_dimension",
                FamilySymbol when detailCategory != null && type.Category?.Id == detailCategory => "detail_component",
                _ => null
            };
            if (key == null || kind != null && key != kind) continue;
            if (name != null && !Contains(type.Name, name) && !Contains(type.FamilyName, name)) continue;
            types.Add((type, key, type.FamilyName));
        }
        var rows = types.OrderBy(t => t.Kind, StringComparer.Ordinal).ThenBy(t => t.Item.Id.Value).ToArray();
        return Page(args, "types", rows, t => new
        {
            id = t.Item.Id.Value, kind = t.Kind, family = t.Family, name = t.Item.Name,
            category = t.Item.Category?.Name,
            is_masking = t.Item is FilledRegionType region ? region.IsMasking : (bool?)null,
            style_type = t.Item is SpotDimensionType spot ? spot.StyleType.ToString() : null
        });
    }

    // ---------- Export ----------

    private static Dictionary<string, (long Length, DateTime Written)> SnapshotExportFiles(string directory, string extension)
    {
        var snapshot = new Dictionary<string, (long Length, DateTime Written)>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.GetFiles(directory))
        {
            string suffix = Path.GetExtension(path).ToLowerInvariant();
            if (suffix != extension && !(extension == ".dwg" && suffix is ".pcp" or ".ctb" or ".stb" or
                    ".tif" or ".tiff" or ".jpg" or ".jpeg" or ".png" or ".bmp")) continue;
            var info = new FileInfo(path);
            snapshot[info.FullName] = (info.Length, info.LastWriteTimeUtc);
        }
        return snapshot;
    }

    private static string SafeExportFileName(string? title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((title ?? "").Select(c => invalid.Contains(c) || c is '\\' or '/' ? '_' : c).ToArray())
            .Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "export" : cleaned;
    }

    internal static object ExportDocuments(Document doc, string op, JsonElement args, CancellationToken token)
    {
        bool pdf = op == "export_views_pdf";
        if (!pdf && op != "export_views_dwg") throw new ArgumentException("Unknown export operation.");
        var viewIds = Ids(args, "view_ids");
        if (viewIds.Length == 0) throw new ArgumentException("Supply at least one view_id.");
        if (viewIds.Distinct().Count() != viewIds.Length) throw new ArgumentException("Choose distinct view_ids.");
        var views = new List<View>();
        foreach (var id in viewIds)
        {
            token.ThrowIfCancellationRequested();
            var view = doc.GetElement(new ElementId(id)) as View
                ?? throw new ArgumentException($"Element {id} is not an exportable view or sheet.");
            if (view.IsTemplate) throw new ArgumentException($"View {id} is a view template and cannot be exported.");
            if (!view.CanBePrinted) throw new ArgumentException($"View '{view.Name}' ({id}) cannot be printed or exported.");
            views.Add(view);
        }
        string rawDirectory = Nonblank(args, "output_directory");
        if (rawDirectory.IndexOf('\0') >= 0) throw new ArgumentException("output_directory contains a null character.");
        if (!Path.IsPathFullyQualified(rawDirectory))
            throw new ArgumentException("output_directory must be a rooted absolute path.");
        string outputDirectory;
        try { outputDirectory = Path.GetFullPath(rawDirectory); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("output_directory is not a valid path.", ex);
        }
        if (File.Exists(outputDirectory)) throw new ArgumentException("output_directory points to a file.");
        Directory.CreateDirectory(outputDirectory);
        string extension = pdf ? ".pdf" : ".dwg";
        var before = SnapshotExportFiles(outputDirectory, extension);
        string? issue = null, combinedPath = null;
        // Export is synchronous and writes outside Revit transactions. Once it
        // starts, a late cancellation cannot tell us what reached the disk.
        void RunExport(Func<bool> write)
        {
            token.ThrowIfCancellationRequested();
            // Revit picks the file names for sheet sets and CAD references.
            // Checking just the requested prefix can miss a shared image.
            bool occupied = combinedPath == null ? before.Count != 0 : File.Exists(combinedPath);
            if (occupied && !Flag(args, "allow_overwrite"))
                throw new ArgumentException("Existing export files could be replaced. Choose a fresh output_directory or a new combined PDF name. Use allow_overwrite=true only if replacement is intended.");
            try
            {
                if (!write()) issue = "Revit reported an incomplete export.";
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                issue = $"Revit stopped the export. {e.Message}";
            }
        }
        if (pdf)
        {
            string? fileName = args.TryGetProperty("file_name", out _) ? Text(args, "file_name") : null;
            if (fileName != null && (string.IsNullOrWhiteSpace(fileName) ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || fileName.Contains('\\') ||
                fileName.Contains('/') || fileName.Contains("..")))
                throw new ArgumentException("file_name must be a plain nonblank file name without path separators or '..'.");
            bool combine = args.TryGetProperty("combine", out var combineFlag) ? combineFlag.GetBoolean() : fileName != null;
            string? baseName = null;
            using var options = new PDFExportOptions();
            if (args.TryGetProperty("color_depth", out var color))
                options.ColorDepth = Enum.Parse<ColorDepthType>(color.GetString()!);
            if (args.TryGetProperty("raster_quality", out var quality))
                options.RasterQuality = Enum.Parse<RasterQualityType>(quality.GetString()!);
            if (args.TryGetProperty("hide_crop_boundaries", out var hideCrop)) options.HideCropBoundaries = hideCrop.GetBoolean();
            if (args.TryGetProperty("hide_scope_boxes", out var hideScope)) options.HideScopeBoxes = hideScope.GetBoolean();
            if (args.TryGetProperty("hide_reference_plane", out var hidePlane)) options.HideReferencePlane = hidePlane.GetBoolean();
            if (args.TryGetProperty("stop_on_error", out var stop)) options.StopOnError = stop.GetBoolean();
            options.Combine = combine;
            if (combine)
            {
                baseName = fileName ?? SafeExportFileName(doc.Title);
                if (baseName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) baseName = baseName[..^4];
                if (string.IsNullOrWhiteSpace(baseName)) throw new ArgumentException("Supply a nonblank file_name.");
                options.FileName = baseName;
            }
            int maxPdfNameLen = combine
                ? baseName!.Length + 4
                : views.Max(v => SafeExportFileName($"{v.ViewType}-{v.Name}").Length + 16);
            if (outputDirectory.Length + 1 + maxPdfNameLen > 248)
                throw new ArgumentException("The PDF export path would exceed Windows MAX_PATH (260 characters). Choose a shorter output_directory or file_name.");
            if (combine) combinedPath = Path.Combine(outputDirectory, baseName + ".pdf");
            RunExport(() => doc.Export(outputDirectory, views.Select(v => v.Id).ToList(), options));
        }
        else
        {
            string prefix = args.TryGetProperty("file_name_prefix", out _) ? Text(args, "file_name_prefix") ?? "" : "";
            if (prefix.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || prefix.Contains('\\') ||
                prefix.Contains('/') || prefix.Contains(".."))
                throw new ArgumentException("file_name_prefix must not contain path separators or '..'.");
            string? setupName = args.TryGetProperty("setup_name", out _) ? Nonblank(args, "setup_name") : null;
            using var options = setupName != null
                ? (DWGExportOptions.GetPredefinedOptions(doc, setupName) ??
                   throw new ArgumentException($"No DWG export setup named '{setupName}'."))
                : new DWGExportOptions();
            if (args.TryGetProperty("merged_views", out var merged)) options.MergedViews = merged.GetBoolean();
            // Revit's native DWG exporter pops a blocking modal TaskDialog if the generated path exceeds MAX_PATH (260).
            string effectivePrefix = string.IsNullOrEmpty(prefix) ? SafeExportFileName(doc.Title) : prefix;
            int maxDwgNameLen = views.Max(v =>
            {
                string viewSuffix = v is ViewSheet sheet
                    ? $"Sheet - {sheet.SheetNumber} - {sheet.Name}"
                    : $"{v.ViewType} - {v.Name}";
                return effectivePrefix.Length + 1 + viewSuffix.Length + 24;
            });
            if (outputDirectory.Length + 1 + maxDwgNameLen > 248)
                throw new ArgumentException("The DWG export path would exceed Windows MAX_PATH (260 characters). Choose a shorter output_directory or shorter file_name_prefix.");
            RunExport(() => doc.Export(outputDirectory, prefix, views.Select(v => v.Id).ToList(), options));
        }
        Dictionary<string, (long Length, DateTime Written)> after;
        try { after = SnapshotExportFiles(outputDirectory, extension); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Export outcome unknown. Check '{outputDirectory}' before exporting again. {e.Message}", e);
        }
        var exportedFiles = new List<object>();
        var companions = new List<object>();
        long totalBytes = 0;
        foreach (var pair in after.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (before.TryGetValue(pair.Key, out var prior) && prior.Length == pair.Value.Length && prior.Written == pair.Value.Written)
                continue;
            var file = new { path = pair.Key, name = Path.GetFileName(pair.Key), bytes = pair.Value.Length };
            if (pair.Value.Length <= 0)
                issue ??= $"Exported file '{pair.Key}' is empty.";
            if (!Path.GetExtension(pair.Key).Equals(extension, StringComparison.OrdinalIgnoreCase) ||
                combinedPath != null && !string.Equals(pair.Key, combinedPath, StringComparison.OrdinalIgnoreCase))
            {
                companions.Add(file);
                continue;
            }
            exportedFiles.Add(file);
            totalBytes += pair.Value.Length;
        }
        if (exportedFiles.Count == 0) issue ??= combinedPath == null
            ? $"No new or updated {extension} files were found." : $"Expected a new or updated PDF at '{combinedPath}'.";
        else if (combinedPath == null && exportedFiles.Count < views.Count)
            issue ??= $"Only {exportedFiles.Count} {extension} files changed for {views.Count} requested views.";
        // Keep the outcome before potentially large arrays. The activity
        // panel intentionally reads just the start of each response.
        var report = new Dictionary<string, object> { ["status"] = issue == null ? "success" : "incomplete" };
        if (issue != null)
        {
            report["is_error"] = true;
            report["reason"] = "export_incomplete";
            report["error"] = $"{issue} Check '{outputDirectory}' before exporting again.";
        }
        if (token.IsCancellationRequested) report["cancel_requested"] = true;
        report["format"] = pdf ? "pdf" : "dwg";
        report["output_directory"] = outputDirectory;
        report["file_count"] = exportedFiles.Count;
        report["total_bytes"] = totalBytes;
        report["view_ids"] = viewIds;
        report["files"] = exportedFiles;
        if (companions.Count != 0)
        {
            report["companion_count"] = companions.Count;
            report["companion_files"] = companions;
        }
        return report;
    }
}
