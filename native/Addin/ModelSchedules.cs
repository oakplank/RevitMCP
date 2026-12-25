using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static ViewSchedule[] MatchingSchedules(Document doc, JsonElement args)
    {
        var name = Text(args, "schedule_name");
        bool exact = args.TryGetProperty("exact_match", out var value) && value.GetBoolean();
        using var collector = new FilteredElementCollector(doc);
        return collector.OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>()
            .Where(s => !s.IsTemplate && !s.IsInternalKeynoteSchedule &&
                (name == null || (exact ? s.Name.Equals(name, StringComparison.OrdinalIgnoreCase) : Contains(s.Name, name))))
            .OrderBy(s => s.Name).ThenBy(s => s.Id.Value).ToArray();
    }

    private static ViewSchedule ScheduleById(Document doc, JsonElement id) =>
        doc.GetElement(new ElementId(ParseId(id))) is ViewSchedule { IsTemplate: false } schedule
            ? schedule : throw new ArgumentException($"No schedule with ID {id}.");

    private static ViewSchedule ResolveSchedule(Document doc, JsonElement args)
    {
        var name = Text(args, "schedule_name");
        if (args.TryGetProperty("schedule_id", out var id))
        {
            if (name != null) throw new ArgumentException("Supply either schedule_id or schedule_name.");
            return ScheduleById(doc, id);
        }
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Supply schedule_id or schedule_name.");
        var matches = MatchingSchedules(doc, args);
        return matches.Length == 1 ? matches[0] : throw new ArgumentException(
            $"Found {matches.Length} schedules for '{name}'. Call list_schedules and supply schedule_id.");
    }

    private static object Schedules(Document doc, JsonElement args) =>
        Page(args, "schedules", MatchingSchedules(doc, args), ScheduleSummary, 200);

    private static ElementId[] SchedulePlacementIds(ViewSchedule schedule, bool strict = false)
    {
        var seen = new HashSet<long>();
        var ids = new List<ElementId>();
        bool split = false;
        int count = 1;
        try
        {
            split = schedule.IsSplit();
            count = Math.Max(1, schedule.GetSegmentCount());
        }
        catch (Exception e) when (!strict && RecoverableReadError(e)) { }
        int maxSeg = split ? count : 1;
        for (int seg = -1; seg < maxSeg; seg++)
        {
            IList<ElementId> chunk;
            try { chunk = schedule.GetScheduleInstances(seg); }
            catch (Exception e) when (!strict && RecoverableReadError(e)) { continue; }
            foreach (var id in chunk)
                if (seen.Add(id.Value)) ids.Add(id);
        }
        ids.Sort((a, b) => a.Value.CompareTo(b.Value));
        return ids.ToArray();
    }

    private static Dictionary<string, object?> ScheduleSummary(ViewSchedule schedule)
    {
        var doc = schedule.Document;
        var def = schedule.Definition;
        // Collect both whole-schedule (-1) and split-segment (0..N-1) placements.
        var placements = SchedulePlacementIds(schedule).Select(id =>
        {
            var instance = (ScheduleSheetInstance)doc.GetElement(id);
            var sheet = doc.GetElement(instance.OwnerViewId) as ViewSheet;
            return new
            {
                instance_id = id.Value, segment_index = instance.SegmentIndex,
                sheet_id = sheet?.Id.Value, sheet_number = sheet?.SheetNumber, sheet_name = sheet?.Name
            };
        }).ToArray();
        // Revit associates filtered instances with sheet-specific copies. A
        // primary schedule with no direct instances can still appear on sheets.
        bool unknown = def.IsFilteredBySheet && placements.Length == 0;
        return new()
        {
            ["id"] = schedule.Id.Value, ["name"] = schedule.Name, ["category_id"] = IdValue(def.CategoryId),
            ["is_titleblock_revision_schedule"] = schedule.IsTitleblockRevisionSchedule,
            ["is_filtered_by_sheet"] = def.IsFilteredBySheet, ["field_count"] = def.GetFieldCount(),
            ["placed_on_sheet_count"] = unknown ? null : placements.Select(p => p.sheet_id).Distinct().Count(),
            ["placement_count"] = unknown ? null : placements.Length,
            ["placements"] = unknown ? null : placements
        };
    }

    private static object? FilterValue(ScheduleFilter filter)
    {
        if (filter.IsNullValue) return null;
        if (filter.IsStringValue) return filter.GetStringValue();
        if (filter.IsDoubleValue) return filter.GetDoubleValue();
        if (filter.IsIntegerValue) return filter.GetIntegerValue();
        if (filter.IsElementIdValue) return new { element_id = filter.GetElementIdValue().Value };
        return null;
    }

    private static object ScheduleInfo(ViewSchedule schedule, double[]? requestedHeightsFt = null)
    {
        var summary = ScheduleSummary(schedule);
        var def = schedule.Definition;
        summary["is_itemized"] = def.IsItemized;
        summary["is_material_takeoff"] = def.IsMaterialTakeoff;
        summary["is_key_schedule"] = def.IsKeySchedule;
        bool isSplit = false;
        int segmentCount = 1;
        double?[]? segmentHeightsMm = null;
        try
        {
            isSplit = schedule.IsSplit();
            segmentCount = schedule.GetSegmentCount();
            if (segmentCount > 0)
            {
                var heights = new double?[segmentCount];
                for (int i = 0; i < segmentCount; i++)
                {
                    double h = schedule.GetSegmentHeight(i);
                    heights[i] = double.IsFinite(h) && h > 0 && h < 1e9 ? Math.Round(h * PaperMm, 2) : null;
                }
                segmentHeightsMm = heights;
            }
        }
        catch (Exception e) when (RecoverableReadError(e)) { }
        summary["is_split"] = isSplit;
        summary["segment_count"] = segmentCount;
        summary["segment_heights_mm"] = segmentHeightsMm;
        if (requestedHeightsFt != null)
            summary["requested_body_heights_mm"] = requestedHeightsFt.Select(h => Math.Round(h * PaperMm, 2)).ToArray();
        summary["settings"] = new
        {
            itemized = def.IsItemized, show_headers = def.ShowHeaders, show_title = def.ShowTitle,
            show_grid_lines = def.ShowGridLines, show_grand_total = def.ShowGrandTotal,
            show_grand_total_count = def.ShowGrandTotal && def.ShowGrandTotalCount,
            grand_total_title = def.ShowGrandTotal && def.ShowGrandTotalTitle ? def.GrandTotalTitle : null
        };
        summary["filters"] = def.GetFilters().Select(f => new
        {
            field_id = f.FieldId.IntegerValue, comparison = f.FilterType.ToString(), value = FilterValue(f)
        }).ToArray();
        summary["sort_groups"] = def.GetSortGroupFields().Select(f => new
        {
            field_id = f.FieldId.IntegerValue, order = f.SortOrder.ToString(), show_header = f.ShowHeader,
            show_footer = f.ShowFooter, show_footer_count = f.ShowFooter && f.ShowFooterCount, blank_line = f.ShowBlankLine
        }).ToArray();
        summary["fields"] = def.GetFieldOrder().Select(id =>
        {
            var field = def.GetField(id);
            return new
            {
                field_id = id.IntegerValue, name = field.GetName(), heading = field.ColumnHeading,
                hidden = field.IsHidden, width_mm = field.SheetColumnWidth * 304.8,
                alignment = field.HorizontalAlignment.ToString(), display = field.DisplayType.ToString(), calculated = field.IsCalculatedField,
                parameter_id = IdValue(field.ParameterId), field_type = field.FieldType.ToString()
            };
        }).ToArray();
        return new { status = "success", schedule = summary };
    }

    private static object AvailableFields(ViewSchedule schedule, JsonElement args)
    {
        var def = schedule.Definition;
        var used = def.GetFieldOrder().Select(id => def.GetField(id))
            .Where(f => f.HasSchedulableField)
            .Select(f => (f.FieldType, f.ParameterId.Value)).ToHashSet();
        var fragment = Text(args, "name_contains");
        var available = def.GetSchedulableFields().Select(f => new
        {
            name = f.GetName(schedule.Document), field_type = f.FieldType.ToString(),
            parameter_id = IdValue(f.ParameterId), in_use = used.Contains((f.FieldType, f.ParameterId.Value))
        }).Where(f => Contains(f.name, fragment)).OrderBy(f => f.name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.parameter_id).ThenBy(f => f.field_type).ToArray();
        var result = Page(args, "fields", available, f => f, 50);
        result["schedule_id"] = schedule.Id.Value;
        return result;
    }

    private static object CompareFields(ViewSchedule a, ViewSchedule b, JsonElement args)
    {
        // Field IDs are local to each schedule. Compare the actual definitions,
        // keeping position and repeated headings instead of indexing by name.
        static ScheduleColumn[] Columns(ViewSchedule s)
        {
            var def = s.Definition;
            return def.GetFieldOrder().Select(id => def.GetField(id))
                .Select(f => new ScheduleColumn(f.GetName(), f.ColumnHeading, f.IsHidden,
                    f.FieldType.ToString(), IdValue(f.ParameterId))).ToArray();
        }
        var left = Columns(a);
        var right = Columns(b);
        var changes = Enumerable.Range(0, Math.Max(left.Length, right.Length))
            .Select(i => new { position = i, first = left.ElementAtOrDefault(i), second = right.ElementAtOrDefault(i) })
            .Where(pair => pair.first != pair.second).ToArray();
        var page = Page(args, "differences", changes, change => change, 50);
        page["first"] = new { id = a.Id.Value, name = a.Name, field_count = left.Length };
        page["second"] = new { id = b.Id.Value, name = b.Name, field_count = right.Length };
        return page;
    }

    private sealed record ScheduleColumn(string name, string heading, bool hidden, string field_type, long? parameter_id);

    private static object ScheduleRows(ViewSchedule schedule, JsonElement args)
    {
        using var table = schedule.GetTableData();
        using var body = table.GetSectionData(SectionType.Body);
        var def = schedule.Definition;
        var headings = def.GetFieldOrder().Select(id => def.GetField(id))
            .Where(f => !f.IsHidden).Select(f => f.ColumnHeading).ToArray();
        int first = body.FirstColumnNumber;
        int[] indices = args.TryGetProperty("column_indices", out var requested)
            ? requested.EnumerateArray().Select(i => i.GetInt32()).ToArray()
            : Enumerable.Range(first, body.NumberOfColumns).ToArray();
        if (indices.Distinct().Count() != indices.Length || indices.Any(i => i < first || i - first >= body.NumberOfColumns))
            throw new ArgumentException("Select distinct column_indices from the columns returned by get_schedule_rows.");
        var columns = indices.Select(i => new
        {
            column_index = i,
            heading = headings.Length == body.NumberOfColumns ? headings[i - first] : null
        }).ToArray();
        var result = Page(args, "rows", body.NumberOfRows, i =>
        {
            int row = body.FirstRowNumber + i;
            return new
            {
                row_index = row,
                cells = columns.Select(c => schedule.GetCellText(SectionType.Body, row, c.column_index)).ToArray()
            };
        }, 100, "max_rows");
        result["schedule"] = ScheduleSummary(schedule);
        result["row_scope"] = "Formatted rows can include headers, groups, totals and blanks. Use summarize_elements with category_name and view_id set to the schedule ID to count local instances.";
        result["columns"] = columns;
        return result;
    }
}
