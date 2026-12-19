using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static object Sheets(Document doc, JsonElement args)
    {
        string? number = Text(args, "sheet_number"), name = Text(args, "name_contains");
        bool contents = args.TryGetProperty("include_contents", out var include) && include.GetBoolean();
        using var collector = new FilteredElementCollector(doc);
        var sheets = collector.OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
            .Where(s => !s.IsTemplate && Contains(s.Name, name) && (number == null ||
                s.SheetNumber.Equals(number, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id.Value).ToArray();

        // GetAllPlacedViews excludes schedules. Index instances once, including
        // split segments, but leave out title block revision schedules.
        using var scheduleCollector = new FilteredElementCollector(doc);
        var schedules = scheduleCollector.OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
            .Where(i => !i.IsTitleblockRevisionSchedule).OrderBy(i => i.Id.Value).ToLookup(i => i.OwnerViewId.Value);
        return Page(args, "sheets", sheets, s =>
        {
            ICollection<ElementId> views = s.IsPlaceholder ? Array.Empty<ElementId>() : s.GetAllPlacedViews();
            var placed = schedules[s.Id.Value];
            return new
            {
                id = s.Id.Value, sheet_number = s.SheetNumber, name = s.Name, placeholder = s.IsPlaceholder,
                view_count = views.Count, schedule_placement_count = placed.Count(),
                views = contents ? views.OrderBy(id => id.Value).Select(id =>
                    new { id = id.Value, name = doc.GetElement(id)?.Name }).ToArray() : null,
                schedules = contents ? placed.Select(i => new
                {
                    schedule_id = i.ScheduleId.Value, name = doc.GetElement(i.ScheduleId)?.Name,
                    placement_id = i.Id.Value, segment_index = i.SegmentIndex
                }).ToArray() : null
            };
        }, 30);
    }

    private static object Warnings(Document doc, JsonElement args)
    {
        var contains = Text(args, "contains");
        long? id = args.TryGetProperty("element_id", out var field) ? ParseId(field) : null;
        var warnings = doc.GetWarnings()
            .Where(w => Contains(w.GetDescriptionText(), contains)
                && (!id.HasValue || w.GetFailingElements().Any(e => e.Value == id)))
            .OrderBy(w => w.GetDescriptionText(), StringComparer.Ordinal).ToArray();
        return Page(args, "warnings", warnings, w =>
        {
            var ids = w.GetFailingElements();
            return new
            {
                message = w.GetDescriptionText(), severity = w.GetSeverity().ToString(),
                affected_count = ids.Count, element_ids = ids.Select(e => e.Value).Order().Take(100).ToArray(),
                ids_truncated = ids.Count > 100
            };
        }, 30);
    }

    private readonly record struct GroupKey(string State, string? Value = null, long? Id = null);

    private static GroupKey ParameterGroup(IList<Parameter> parameters)
    {
        if (parameters.Count == 0) return new("missing");
        if (parameters.Count > 1) return new("ambiguous");
        var p = parameters[0];
        if (!p.HasValue) return new("blank");
        var text = p.StorageType == StorageType.String ? p.AsString() : p.AsValueString();
        text ??= p.StorageType switch
        {
            StorageType.Double => p.AsDouble().ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            StorageType.Integer => p.AsInteger().ToString(),
            StorageType.ElementId => p.AsElementId().Value.ToString(),
            _ => null
        };
        return string.IsNullOrWhiteSpace(text) ? new("blank") : new("value", text);
    }

    // The drill-down must match the summary, including type fallback, blank
    // instance values and duplicate display names. Cache only for this request.
    private static Func<Element, GroupKey> Classifier(Document doc, string group, string? parameter)
    {
        var lookup = new Dictionary<long, GroupKey>();
        return e =>
        {
            if (parameter != null)
            {
                var values = FindParameter(e, parameter);
                if (values.Count != 0) return ParameterGroup(values);
            }
            var id = group == "level" ? e.LevelId : e.GetTypeId();
            if (id == ElementId.InvalidElementId) return new("missing");
            if (lookup.TryGetValue(id.Value, out var cached)) return cached;
            var owner = doc.GetElement(id);
            return lookup[id.Value] = owner == null ? new("missing")
                : parameter != null ? ParameterGroup(FindParameter(owner, parameter))
                : new("value", owner is ElementType t ? $"{t.FamilyName} / {TypeName(t)}" : owner.Name, id.Value);
        };
    }

    private static object Summarize(Document doc, JsonElement args, CancellationToken token)
    {
        var group = Text(args, "group_by") ?? "type";
        var parameter = Text(args, "parameter_name");
        if ((group == "parameter") != (parameter != null) || parameter?.Length == 0)
            throw new ArgumentException("Use parameter_name only with group_by=parameter. Provide a nonblank name.");
        using var collector = Instances(doc, args);
        var classify = Classifier(doc, group, parameter);
        var tests = Conditions(doc, args);

        // Aggregate once on the Revit thread. Never send every instance to
        // the model just to count the values or find a missing parameter.
        var groups = new Dictionary<GroupKey, (int Count, long Example)>();
        int total = 0;
        foreach (Element element in collector)
        {
            token.ThrowIfCancellationRequested();
            if (tests != null && !tests(element)) continue;
            var key = classify(element);
            var (count, example) = groups.GetValueOrDefault(key);
            groups[key] = (count + 1, count == 0 ? element.Id.Value : Math.Min(example, element.Id.Value));
            total++;
        }
        var ordered = groups.OrderByDescending(g => g.Value.Count).ThenBy(g => g.Key.State, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Value, StringComparer.Ordinal).ThenBy(g => g.Key.Id).ToArray();
        var result = Page(args, "groups", ordered, g => new
        {
            state = g.Key.State, value = g.Key.Value, id = g.Key.Id, count = g.Value.Count, example_id = g.Value.Example
        }, 50);
        result["group_by"] = group;
        result["parameter_name"] = parameter;
        result["instance_count"] = total;
        return result;
    }
}
