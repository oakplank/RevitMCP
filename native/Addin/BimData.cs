using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static object Sheets(Document doc, JsonElement args)
    {
        string? number = Text(args, "sheet_number"), name = Text(args, "name_contains");
        long? collection = args.TryGetProperty("sheet_collection_id", out var group) ? ParseId(group) : null;
        bool contents = args.TryGetProperty("include_contents", out var include) && include.GetBoolean();
        using var collector = new FilteredElementCollector(doc);
        var sheets = collector.OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
            .Where(s => !s.IsTemplate && Contains(s.Name, name) &&
                (collection == null || IdValue(s.SheetCollectionId) == collection) && (number == null ||
                s.SheetNumber.Equals(number, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(s => s.SheetNumber, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id.Value).ToArray();

        // GetAllPlacedViews excludes schedules. Index instances once, including
        // split segments. Count title block revision schedules separately.
        using var scheduleCollector = new FilteredElementCollector(doc);
        var schedules = scheduleCollector.OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>()
            .OrderBy(i => i.Id.Value).ToLookup(i => i.OwnerViewId.Value);
        return Page(args, "sheets", sheets, s =>
        {
            ICollection<ElementId> views = s.IsPlaceholder ? Array.Empty<ElementId>() : s.GetAllPlacedViews();
            var all = schedules[s.Id.Value];
            var placed = all.Where(i => !i.IsTitleblockRevisionSchedule).ToArray();
            var row = new Dictionary<string, object?>
            {
                ["id"] = s.Id.Value, ["sheet_number"] = s.SheetNumber, ["name"] = s.Name, ["placeholder"] = s.IsPlaceholder,
                ["view_count"] = views.Count, ["schedule_placement_count"] = placed.Length,
                ["title_block_revision_schedule_count"] = all.Count() - placed.Length,
                ["views"] = contents && !s.IsPlaceholder ? s.GetAllViewports().Select(id => (Viewport)doc.GetElement(id))
                    .OrderBy(p => p.ViewId.Value).ThenBy(p => p.Id.Value).Select(p =>
                    {
                        var view = doc.GetElement(p.ViewId) as View;
                        using var label = p.GetLabelOutline();
                        return new
                        {
                            id = p.ViewId.Value, name = view?.Name, placement_id = p.Id.Value, view_type = view?.ViewType.ToString(),
                            scale = DrawingScale(view), title_on_sheet = SheetTitle(view), title_override = SheetTitleOverride(view),
                            label_measured = label is { IsEmpty: false }
                        };
                    }).ToArray() : contents ? Array.Empty<object>() : null,
                ["schedules"] = contents ? placed.Select(i => new
                {
                    schedule_id = i.ScheduleId.Value, name = doc.GetElement(i.ScheduleId)?.Name,
                    placement_id = i.Id.Value, segment_index = i.SegmentIndex
                }).ToArray() : null
            };
            AddSheetCollection(row, s);
            return row;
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
    private static Func<Element, GroupKey> Classifier(Document doc, string? parameter, bool compareText = false)
    {
        GroupKey Describe(IList<Parameter> fields) =>
            compareText ? TextForComparison(fields, parameter!) : ParameterGroup(fields);
        var lookup = new Dictionary<long, GroupKey>();
        return e =>
        {
            if (parameter != null)
            {
                var values = FindParameter(e, parameter);
                if (values.Count != 0) return Describe(values);
            }
            var id = e.GetTypeId();
            if (id == ElementId.InvalidElementId) return new("missing");
            if (lookup.TryGetValue(id.Value, out var cached)) return cached;
            var owner = doc.GetElement(id);
            return lookup[id.Value] = owner == null ? new("missing")
                : parameter != null ? Describe(FindParameter(owner, parameter))
                : new("value", owner is ElementType t ? $"{t.FamilyName} / {TypeName(t)}" : owner.Name, id.Value);
        };
    }

    // Preserve the existing allocation-free key for a single field. Compare
    // combinations structurally: values may themselves contain any delimiter.
    private readonly record struct GroupRow(GroupKey First, GroupKey[]? More)
    {
        public bool Equals(GroupRow other) => First == other.First && More.AsSpan().SequenceEqual(other.More);
        public override int GetHashCode()
        {
            if (More == null) return First.GetHashCode();
            var hash = new HashCode();
            hash.Add(First);
            foreach (var part in More) hash.Add(part);
            return hash.ToHashCode();
        }
        internal GroupKey this[int index] => index == 0 ? First : More![index - 1];
    }

    // Read once per instance. Accumulate converted values before rounding.
    // A missing property cannot contribute a zero to a complete sum.
    private struct Quantity
    {
        private int measured, missing, blank, zero;
        private double sum, correction, min, max;

        internal readonly bool Absent => missing > 0 && measured == 0 && blank == 0;

        internal void Add(object? cell)
        {
            if (cell == null) { missing++; return; }
            if (cell is "") { blank++; return; }
            var value = (double)cell;
            if (value == 0) zero++;
            if (measured == 0 || value < min) min = value;
            if (measured == 0 || value > max) max = value;
            measured++;
            double adjusted = value - correction;
            double next = sum + adjusted;
            correction = (next - sum) - adjusted;
            sum = next;
        }

        internal readonly object Result()
        {
            bool complete = measured > 0 && missing == 0 && blank == 0;
            var result = new Dictionary<string, object?>
            {
                ["measured"] = measured, ["sum"] = complete ? Math.Round(sum, 9) : null
            };
            if (missing > 0) result["missing"] = missing;
            if (blank > 0) result["blank"] = blank;
            if (zero > 0) result["zero"] = zero;
            if (measured == 0) return result;
            if (!complete) result["subtotal"] = Math.Round(sum, 9);
            result["min"] = Math.Round(min, 9);
            result["max"] = Math.Round(max, 9);
            return result;
        }
    }

    // Inspect only one example when a requested measure was missing.
    // Suggestions never change the filter or the total.
    private static void SuggestMeasures(Document doc, long id, JsonElement units, string[] missing, Dictionary<string, object?> result)
    {
        if (missing.Length == 0 || doc.GetElement(new ElementId(id)) is not { } instance) return;
        var candidates = new List<(string Name, string Key, ForgeTypeId Spec)>();
        foreach (var owner in new[] { instance, doc.GetElement(instance.GetTypeId()) })
        {
            if (owner == null) continue;
            foreach (Parameter p in owner.Parameters)
            {
                if (!p.HasValue || p.StorageType != StorageType.Double) continue;
                var spec = p.Definition.GetDataType();
                if (UnitUtils.IsMeasurableSpec(spec))
                    candidates.Add((p.Definition.Name, ParameterKey(p), spec));
            }
        }
        var choices = new Dictionary<string, object>();
        foreach (var field in missing)
        {
            var unit = DisplayUnit(units.GetProperty(field).GetString()!);
            var compatible = candidates.Where(c => UnitUtils.IsValidUnit(c.Spec, unit))
                .DistinctBy(c => c.Key).ToArray();
            var related = compatible.Where(c => Contains(c.Name, field) || Contains(c.Key, field)).ToArray();
            var keys = (related.Length > 0 ? related : compatible)
                .OrderBy(c => c.Key, StringComparer.Ordinal).Take(5)
                .Select(c => new { name = c.Name, key = c.Key }).ToArray();
            if (keys.Length != 0) choices[field] = keys;
        }
        result["measure_suggestions"] = new
        {
            sample_id = id, compatible_units = choices,
            note = "The sample lacks the requested field. Check the meaning of a suggested key before using it. No substitute was used."
        };
    }

    private static Dictionary<string, object> SummaryScope(JsonElement args, bool linked)
    {
        var scope = new Dictionary<string, object> { ["model"] = linked ? "link" : "host" };
        int budget = 512;
        foreach (var field in args.EnumerateObject())
        {
            if (field.Name is "group_by" or "parameter_name" or "parameter_names" or "measures" or "offset" or "limit"
                or "link_instance_id" or "level_name" or "level_id" or "level_ids" or "level_parameter") continue;
            int size = field.Name.Length + field.Value.GetRawText().Length;
            if (size <= budget)
            {
                scope[field.Name] = field.Value;
                budget -= size;
            }
            else scope["omitted_inputs"] = true;
        }
        return scope;
    }

    private static object Summarize(BimSession session, JsonElement args, CancellationToken token)
    {
        var link = args.TryGetProperty("link_instance_id", out _)
            ? Required<RevitLinkInstance>(session.Document, args, "link_instance_id") : null;
        var doc = link == null ? session.Document : LoadedLink(link);
        var names = Names(args, "parameter_names");
        var group = Text(args, "group_by") ?? (names.Length > 0 ? "parameter" : "type");
        var parameter = names.FirstOrDefault() ?? Text(args, "parameter_name");
        if ((group == "parameter") != (parameter != null) || parameter?.Length == 0)
            throw new ArgumentException("Use parameter_name only with group_by=parameter. Provide a nonblank name.");
        var coverage = new QueryCoverage(doc, args);
        using var collector = Instances(doc, args, link == null ? session : null, token, coverage.Scope, link);
        var classify = Classifier(doc, parameter);
        var extra = names.Skip(1).Select(name => Classifier(doc, name)).ToArray();
        bool byLevel = group == "level";
        var tests = Conditions(doc, args, coverage);

        TableColumn[] columns = args.TryGetProperty("measures", out var units)
            ? units.EnumerateObject().Select(p => new TableColumn(p.Name, p.Value.GetString()!, aggregate: true)).ToArray()
            : [];
        var totals = new Quantity[columns.Length];
        var groups = new Dictionary<GroupRow, (int Count, long Example, Quantity[]? Values)>();
        int total = 0;
        foreach (Element element in collector?.Cast<Element>() ?? [])
        {
            token.ThrowIfCancellationRequested();
            if (!coverage.Scope.Matches(element, out var level)) continue;
            if (tests != null && !tests(element)) continue;
            if (coverage.Scope.Tags?.Matches(element.Id.Value) == false) continue;
            coverage.Include(element);
            var rest = extra.Length == 0 ? null : new GroupKey[extra.Length];
            for (int i = 0; i < extra.Length; i++) rest![i] = extra[i](element);
            var first = !byLevel ? classify(element) : coverage.Scope.Label(level) is { } label
                ? new GroupKey("value", label, level.Value) : new GroupKey("missing");
            var key = new GroupRow(first, rest);
            var (count, example, values) = groups.GetValueOrDefault(key);
            if (columns.Length != 0)
            {
                values ??= new Quantity[columns.Length];
                var type = element.GetTypeId();
                for (int i = 0; i < columns.Length; i++)
                {
                    var value = columns[i].Read(element, type);
                    totals[i].Add(value);
                    values[i].Add(value);
                }
            }
            groups[key] = (count + 1, count == 0 ? element.Id.Value : Math.Min(example, element.Id.Value), values);
            total++;
        }
        var ordered = groups.OrderByDescending(g => g.Value.Count);
        for (int i = 0; i <= extra.Length; i++)
        {
            int column = i;
            ordered = ordered.ThenBy(g => g.Key[column].State, StringComparer.Ordinal)
                .ThenBy(g => g.Key[column].Value, StringComparer.Ordinal).ThenBy(g => g.Key[column].Id);
        }
        static object Criterion(GroupKey key) => key.State == "value" ? key.Value! : new { state = key.State };
        object Report(Quantity[] values) => Enumerable.Range(0, columns.Length)
            .ToDictionary(i => columns[i].Name, i => values[i].Result());
        var result = Page(args, "groups", ordered.ToArray(), g =>
        {
            var row = new Dictionary<string, object?>();
            if (names.Length != 0)
                row["where_all"] = names.Select((name, index) => (name, index))
                    .ToDictionary(column => column.name, column => Criterion(g.Key[column.index]));
            else
            {
                var key = g.Key.First;
                row["state"] = key.State;
                row["value"] = key.Value;
                if (link == null) row["id"] = key.Id;
                else if (key.Id != null) row[byLevel ? "linked_level_id" : "linked_type_id"] = key.Id;
            }
            row["count"] = g.Value.Count;
            row[link == null ? "example_id" : "example_linked_id"] = g.Value.Example;
            if (g.Value.Values != null) row["totals"] = Report(g.Value.Values);
            return row;
        }, 50);
        if (columns.Length != 0)
        {
            result["units"] = units;
            result["totals"] = Report(totals);
            if (total > 0 && totals.Any(t => t.Absent))
            {
                var absent = columns.Where((_, i) => totals[i].Absent).Select(c => c.Name).ToArray();
                SuggestMeasures(doc, groups.First().Value.Example, units, absent, result);
            }
            else if (total == 0)
            {
                // A missing filter field can remove every row before grouping.
                var missing = coverage.Exclusions().FirstOrDefault(e =>
                    e.state == "missing" && units.TryGetProperty(e.parameter_name, out _));
                if (missing != null)
                    SuggestMeasures(doc, missing.example_id, units, [missing.parameter_name], result);
            }
        }
        result["group_by"] = group;
        if (names.Length > 0) result["parameter_names"] = names;
        else result["parameter_name"] = parameter;
        result["instance_count"] = total;
        result["query_scope"] = SummaryScope(args, link != null);
        if (link != null) result["link_instance_id"] = link.Id.Value;
        coverage.Report(result);
        return result;
    }
}
