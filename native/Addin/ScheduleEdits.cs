using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static ViewSchedule NewSchedule(Document doc, JsonElement args)
    {
        string kind = Text(args, "schedule_kind") ?? "regular";
        string? category = Text(args, "category_name");
        bool categoryRequired = kind is "regular" or "material_takeoff" or "key";
        if (categoryRequired != (category != null))
            throw new ArgumentException(categoryRequired ? $"Use category_name for a {kind} schedule." : $"Omit category_name for {kind}.");
        var id = category == null ? ElementId.InvalidElementId : CategoryId(doc, category);
        return kind switch
        {
            "regular" when ViewSchedule.IsValidCategoryForSchedule(id) => ViewSchedule.CreateSchedule(doc, id),
            "material_takeoff" when ViewSchedule.IsValidCategoryForMaterialTakeoff(id) => ViewSchedule.CreateMaterialTakeoff(doc, id),
            "key" when ViewSchedule.IsValidCategoryForKeySchedule(id) => ViewSchedule.CreateKeySchedule(doc, id),
            "sheets" => ViewSchedule.CreateSheetList(doc),
            "views" => ViewSchedule.CreateViewList(doc),
            "multi_category" => ViewSchedule.CreateSchedule(doc, ElementId.InvalidElementId),
            _ => throw new ArgumentException($"Category '{category}' does not support a {kind} schedule.")
        };
    }

    private static object AuditSchedule(UIDocument ui, JsonElement args, CancellationToken token)
    {
        var doc = ui.Document;
        if (doc.IsReadOnly || doc.IsModifiable) throw new InvalidOperationException("Schedule audit needs a writable project.");
        // Even a rolled-back field probe can raise DocumentChanged. Only
        // discard the event after Revit confirms the whole group rolled back.
        using var group = new EditGroup(doc, "RevitMCP inspect schedule fields", commitsInside: false);
        using var tx = new Transaction(doc, "Probe fields");
        ScriptEdits.Expect(tx.Start(), TransactionStatus.Started);
        try
        {
            var schedule = NewSchedule(doc, args);
            var d = schedule.Definition;
            var match = Text(args, "name_contains");
            var items = d.GetSchedulableFields().Where(s => Contains(s.GetName(doc), match))
                .OrderBy(s => s.GetName(doc)).ThenBy(s => s.ParameterId.Value).ThenBy(s => s.FieldType).ToArray();
            object Probe(SchedulableField spec)
            {
                token.ThrowIfCancellationRequested();
                string name = spec.GetName(doc);
                var type = spec.FieldType.ToString();
                long id = spec.ParameterId.Value;
                try
                {
                    var found = d.GetFieldOrder().Select(i => d.GetField(i))
                        .FirstOrDefault(f => f.HasSchedulableField && f.ParameterId == spec.ParameterId && f.FieldType == spec.FieldType);
                    var field = found ?? d.AddField(spec);
                    var key = field.FieldId;
                    return new
                    {
                        name, field_type = type, parameter_id = id, existing = found != null,
                        sortable = d.CanSortByField(key), totalable = field.CanTotal(),
                        filter_value = d.CanFilterByValue(key), filter_substring = d.CanFilterBySubstring(key),
                        filter_presence = d.CanFilterByValuePresence(key), filter_exists = d.CanFilterByParameterExistence(key)
                    };
                }
                catch (Autodesk.Revit.Exceptions.ApplicationException e)
                {
                    return new { name, field_type = type, parameter_id = id, unavailable = e.Message };
                }
            }
            var result = Page(args, "fields", items, Probe, 50);
            result["kind"] = Text(args, "schedule_kind") ?? "regular";
            result["category_id"] = IdValue(d.CategoryId);
            result["can_include_links"] = d.CanIncludeLinkedFiles();
            result["can_filter_by_sheet"] = d.IsValidCategoryForFilterBySheet();
            result["formula_creation"] = "The Revit API does not expose a formula setter. Duplicate an existing schedule to retain its formulas.";
            return result;
        }
        finally
        {
            ScriptEdits.Expect(tx.RollBack(), TransactionStatus.RolledBack);
            group.RollBack();
        }
    }

    private static ScheduleField ScheduleColumnByName(ScheduleDefinition d, string name)
    {
        if (name.StartsWith("id:", StringComparison.OrdinalIgnoreCase) && int.TryParse(name.AsSpan(3), out int n)
            && n >= 0 && d.IsValidFieldId(new ScheduleFieldId(n))) return d.GetField(new ScheduleFieldId(n));
        var found = d.GetFieldOrder().Select(id => d.GetField(id)).Where(f =>
            f.GetName().Equals(name, StringComparison.OrdinalIgnoreCase) || f.ColumnHeading.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToList();
        return found.Count == 1 ? found[0] :
            throw new ArgumentException($"Field '{name}' is missing or ambiguous. Use id:<field_id> from get_schedule_info.");
    }

    private static ScheduleField AddColumn(Document doc, ScheduleDefinition d, List<SchedulableField> available, JsonElement input)
    {
        bool simple = input.ValueKind == JsonValueKind.String;
        string? name = simple ? input.GetString() : Text(input, "name");
        string? kind = simple ? null : Text(input, "field_type");
        long? id = !simple && input.TryGetProperty("parameter_id", out var p) ? p.GetInt64() : null;
        if (name == null && id == null) throw new ArgumentException("Supply name or parameter_id to add a field.");
        var matches = available.Where(f => (name == null || f.GetName(doc).Equals(name, StringComparison.OrdinalIgnoreCase)) &&
            (kind == null || f.FieldType.ToString().Equals(kind, StringComparison.OrdinalIgnoreCase)) &&
            (id == null || f.ParameterId.Value == id)).Take(2).ToArray();
        if (matches.Length != 1)
            throw new ArgumentException($"Unknown or ambiguous field '{name ?? id.ToString()}'. Use audit_schedule_capabilities or list_schedule_available_fields and include field_type.");
        var existing = d.GetFieldOrder().Select(i => d.GetField(i))
            .FirstOrDefault(f => f.HasSchedulableField && f.FieldType == matches[0].FieldType && f.ParameterId == matches[0].ParameterId);
        return existing ?? d.AddField(matches[0]);
    }

    private static void ConfigureField(ScheduleField field, JsonElement input)
    {
        if (input.ValueKind == JsonValueKind.String) return;
        if (input.TryGetProperty("heading", out var text)) field.ColumnHeading = text.GetString();
        if (input.TryGetProperty("hidden", out var hidden)) field.IsHidden = hidden.GetBoolean();
        if (input.TryGetProperty("width_mm", out var width)) field.SheetColumnWidth = width.GetDouble() / 304.8;
        if (Text(input, "alignment") is string align) field.HorizontalAlignment = Enum.Parse<ScheduleHorizontalAlignment>(align);
        if (Text(input, "display") is string display) field.DisplayType = Enum.Parse<ScheduleFieldDisplayType>(display);
    }

    private static ScheduleFilter MakeFilter(Document doc, ScheduleDefinition d, JsonElement input)
    {
        var field = ScheduleColumnByName(d, Nonblank(input, "field"));
        var id = field.FieldId;
        var comparison = Enum.Parse<ScheduleFilterType>(Nonblank(input, "comparison"));
        bool value = input.TryGetProperty("value", out var v);
        bool reference = input.TryGetProperty("element_id", out var refId);
        var unit = Text(input, "unit");
        if (comparison is ScheduleFilterType.HasParameter or ScheduleFilterType.HasValue or ScheduleFilterType.HasNoValue)
        {
            if (value || reference || unit != null) throw new ArgumentException("Presence filters do not take a value.");
            return new(id, comparison);
        }
        if (value == reference) throw new ArgumentException("Filter requires value or element_id.");
        if (reference)
        {
            var element = new ElementId(ParseId(refId));
            if (unit != null || doc.GetElement(element) == null) throw new ArgumentException("Check the filter element_id and omit unit.");
            return new(id, comparison, element);
        }
        if (unit != null) return new(id, comparison, Measure(doc, field.GetSpecTypeId(), v, unit));
        return v.ValueKind switch
        {
            JsonValueKind.String => new(id, comparison, v.GetString()),
            JsonValueKind.Number when v.TryGetInt32(out int i) => new(id, comparison, i),
            JsonValueKind.True or JsonValueKind.False => new(id, comparison, v.GetBoolean() ? 1 : 0),
            _ => throw new ArgumentException("Include a unit for a schedule measurement filter.")
        };
    }

    private static ScheduleSortGroupField MakeSort(ScheduleDefinition d, JsonElement input)
    {
        var field = ScheduleColumnByName(d, Nonblank(input, "field"));
        if (!d.CanSortByField(field.FieldId)) throw new ArgumentException($"Cannot sort by {field.GetName()}.");
        var sort = new ScheduleSortGroupField(field.FieldId, Enum.Parse<ScheduleSortOrder>(Text(input, "order") ?? "Ascending"))
        {
            ShowHeader = Flag(input, "show_header"), ShowBlankLine = Flag(input, "blank_line"),
            ShowFooter = Flag(input, "show_footer") || Flag(input, "show_footer_count")
        };
        if (sort.ShowFooter) sort.ShowFooterCount = Flag(input, "show_footer_count");
        return sort;
    }

    private static void ScheduleSettings(ScheduleDefinition d, JsonElement args)
    {
        if (args.TryGetProperty("itemized", out var item)) d.IsItemized = item.GetBoolean();
        if (args.TryGetProperty("show_headers", out var headers)) d.ShowHeaders = headers.GetBoolean();
        if (args.TryGetProperty("show_title", out var title)) d.ShowTitle = title.GetBoolean();
        if (args.TryGetProperty("show_grid_lines", out var lines)) d.ShowGridLines = lines.GetBoolean();
        if (args.TryGetProperty("show_grand_total", out var total)) d.ShowGrandTotal = total.GetBoolean();
        if (args.TryGetProperty("show_grand_total_count", out var count)) d.ShowGrandTotalCount = count.GetBoolean();
        if (Text(args, "grand_total_title") is string label)
        {
            d.ShowGrandTotalTitle = true;
            d.GrandTotalTitle = label;
        }
        if (args.TryGetProperty("include_linked_files", out var links)) d.IncludeLinkedFiles = links.GetBoolean();
        if (args.TryGetProperty("filter_by_sheet", out var bySheet)) d.IsFilteredBySheet = bySheet.GetBoolean();
    }

    private static ViewSchedule EditableSchedule(Document doc, JsonElement args)
    {
        var schedule = ScheduleById(doc, args.GetProperty("schedule_id"));
        if (schedule.IsTitleblockRevisionSchedule || schedule.IsInternalKeynoteSchedule || schedule.Definition.IsEmbedded)
            throw new ArgumentException("This schedule is managed by another Revit object.");
        return schedule;
    }

    private static BimResult EditSchedule(Document doc, string op, JsonElement args)
    {
        bool create = op == "create_schedule";
        var schedule = create ? NewSchedule(doc, args) : EditableSchedule(doc, args);
        if (op == "duplicate_schedule")
        {
            if (!schedule.CanViewBeDuplicated(ViewDuplicateOption.Duplicate)) throw new ArgumentException("Revit cannot duplicate this schedule.");
            schedule = (ViewSchedule)doc.GetElement(schedule.Duplicate(ViewDuplicateOption.Duplicate));
        }
        if (create) schedule.Name = Nonblank(args, "schedule_name");
        else if (args.TryGetProperty("new_name", out _)) schedule.Name = Nonblank(args, "new_name");
        var d = schedule.Definition;
        bool filter = args.TryGetProperty("filters", out var filters);
        bool sort = args.TryGetProperty("sort_fields", out var sorts);
        if (filter) d.ClearFilters();
        if (sort) d.ClearSortGroupFields();
        if (args.TryGetProperty("remove_fields", out var remove))
        {
            var removeIds = remove.EnumerateArray().Select(v => ScheduleColumnByName(d, v.GetString()!).FieldId).ToArray();
            foreach (var id in removeIds)
            {
                if (d.GetFilters().Any(f => f.FieldId == id) || d.GetSortGroupFields().Any(s => s.FieldId == id))
                    throw new ArgumentException("This field is in use. Supply replacement filters or sort_fields before removing it.");
                d.RemoveField(id);
            }
        }
        if (args.TryGetProperty(create ? "fields" : "add_fields", out var fields))
        {
            var available = d.GetSchedulableFields().ToList();
            var seen = new HashSet<int>();
            foreach (var field in fields.EnumerateArray())
            {
                var column = AddColumn(doc, d, available, field);
                if (!seen.Add(column.FieldId.IntegerValue)) throw new ArgumentException($"Repeated field {column.GetName()}.");
                ConfigureField(column, field);
            }
        }
        if (args.TryGetProperty("field_updates", out var updates))
            foreach (var field in updates.EnumerateArray())
            {
                if (field.ValueKind != JsonValueKind.Object || field.TryGetProperty("field_id", out var id) == field.TryGetProperty("name", out _))
                    throw new ArgumentException("Specify one field_id or name with the changed field settings.");
                var column = ScheduleColumnByName(d, id.ValueKind == JsonValueKind.Undefined ? Nonblank(field, "name") : $"id:{id}");
                ConfigureField(column, field);
            }
        if (args.TryGetProperty("field_order", out var order))
            d.SetFieldOrder(order.EnumerateArray().Select(o => ScheduleColumnByName(d, o.GetString()!).FieldId).ToArray());
        if (filter)
            foreach (var f in filters.EnumerateArray()) d.AddFilter(MakeFilter(doc, d, f));
        if (sort)
            foreach (var s in sorts.EnumerateArray()) d.AddSortGroupField(MakeSort(d, s));
        if (args.TryGetProperty("settings", out var settings)) ScheduleSettings(d, settings);
        if (d.GetFieldCount() == 0) throw new ArgumentException("Keep at least one schedule field.");
        return new(() => ScheduleInfo(schedule), ViewId: schedule.Id, ResultIds: [schedule.Id]);
    }

    private static BimResult SplitSchedule(Document doc, JsonElement args)
    {
        var schedule = EditableSchedule(doc, args);
        if (schedule.Definition.IsFilteredBySheet)
            throw new ArgumentException("A schedule with filter_by_sheet=true cannot be split.");
        bool mergeAll = Flag(args, "merge_all");
        bool byCount = args.TryGetProperty("segment_count", out var countProp);
        bool byHeights = args.TryGetProperty("segment_heights_mm", out var heightsProp);

        static double? SafeHeight(ViewSchedule s, int index)
        {
            double h = s.GetSegmentHeight(index);
            return double.IsFinite(h) && h > 0 && h < 1e9 ? h : null;
        }

        bool wasSplit = schedule.IsSplit();
        int beforeCount = schedule.GetSegmentCount();
        double?[] beforeHeights = Enumerable.Range(0, beforeCount)
            .Select(i => SafeHeight(schedule, i)).ToArray();

        if (SchedulePlacementIds(schedule, strict: true).Length > 0)
            throw new ArgumentException("Remove existing schedule placements from sheets with remove_view_from_sheet before splitting, re-splitting or merging.");

        if (wasSplit)
        {
            while (schedule.GetSegmentCount() > 1)
                schedule.MergeSegments(1, 0);
            doc.Regenerate();
        }

        int expectedCount = 1;
        double[]? requestedHeightsFt = null;
        if (byCount)
        {
            expectedCount = countProp.GetInt32();
            schedule.Split(expectedCount);
        }
        else if (byHeights)
        {
            requestedHeightsFt = heightsProp.EnumerateArray().Select(h => h.GetDouble() / PaperMm).ToArray();
            expectedCount = requestedHeightsFt.Length + 1;
            schedule.Split(requestedHeightsFt);
        }

        doc.Regenerate();
        int afterCount = schedule.GetSegmentCount();
        bool stateChanged = afterCount != beforeCount ||
            Enumerable.Range(0, afterCount).Any(i =>
            {
                double? a = SafeHeight(schedule, i), b = beforeHeights[i];
                if (a.HasValue != b.HasValue) return true;
                return a.HasValue && Math.Abs(a.Value - b!.Value) > 1e-4;
            });

        object Read()
        {
            int actualCount = schedule.GetSegmentCount();
            bool actualSplit = schedule.IsSplit();
            if (mergeAll)
            {
                if (actualSplit || actualCount != 1)
                    throw new InvalidOperationException($"Schedule '{schedule.Name}' remained split ({actualCount} segments) after merge_all.");
            }
            else if (!actualSplit || actualCount != expectedCount)
            {
                throw new InvalidOperationException($"Expected {expectedCount} schedule segments for '{schedule.Name}', measured {actualCount}.");
            }
            if (requestedHeightsFt != null)
            {
                for (int i = 0; i < requestedHeightsFt.Length; i++)
                {
                    if (SafeHeight(schedule, i) is not double ft || ft <= 0)
                        throw new InvalidOperationException($"Schedule segment {i} did not retain a finite height limit.");
                }
            }
            return ScheduleInfo(schedule, requestedHeightsFt);
        }

        return new(Read, ViewId: schedule.Id, ResultIds: [schedule.Id], ForceChanged: stateChanged);
    }
}
