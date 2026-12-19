using System.Globalization;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static object CompareSchedules(UIApplication app, JsonElement args, CancellationToken token)
    {
        var ui = app.ActiveUIDocument;
        var doc = ui.Document;
        var names = MatchingSchedules(doc, args);
        ViewSchedule ByName(string name)
        {
            var matches = names.Where(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            return matches.Length == 1 ? matches[0] : throw new ArgumentException($"Unknown or ambiguous schedule '{name}'.");
        }
        var byName = Text(args, "overall_schedule_name");
        if (args.TryGetProperty("overall_schedule_id", out var id) == (byName != null))
            throw new ArgumentException("Specify one overall_schedule_id or overall_schedule_name.");
        var overall = byName != null ? ByName(byName) : ScheduleById(doc, id);
        if (new[] { "release_schedule_ids", "release_schedule_names", "release_schedule_name_contains" }
            .Count(k => args.TryGetProperty(k, out _)) != 1)
            throw new ArgumentException("Use exactly one release selector.");
        var exclude = Names(args, "exclude_schedule_names").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = args.TryGetProperty("release_schedule_ids", out var ids)
            ? ids.EnumerateArray().Select(x => ScheduleById(doc, x))
            : args.TryGetProperty("release_schedule_names", out _) ? Names(args, "release_schedule_names").Select(ByName)
            : names.Where(s => s.Id != overall.Id && Contains(s.Name, Nonblank(args, "release_schedule_name_contains")));
        var releases = selected.Where(s => !exclude.Contains(s.Name) &&
            (!Flag(args, "release_schedules_on_sheets_only") || s.GetScheduleInstances(-1).Count > 0)).ToArray();
        if (releases.Length is < 1 or > 30 || releases.Append(overall).Select(s => s.Id).Distinct().Count() != releases.Length + 1)
            throw new ArgumentException("Choose 1 to 30 distinct releases, excluding the overall schedule.");
        var keys = Names(args, "key_fields");
        var quantity = Text(args, "quantity_field");
        string basis = Text(args, "basis") ?? "instances";
        int remaining = 100_000;
        var data = new List<ScheduleData>();
        foreach (var schedule in releases.Prepend(overall))
        {
            token.ThrowIfCancellationRequested();
            var d = schedule.Definition;
            if (d.IsFilteredBySheet || schedule.IsTitleblockRevisionSchedule || schedule.IsInternalKeynoteSchedule)
                throw new ArgumentException($"Cannot establish a single membership for {schedule.Name}.");
            int cap = Math.Min(remaining, Number(args, "max_rows_per_schedule", 10000));
            data.Add(basis == "instances" ? InstanceData(schedule, keys, quantity, cap, token)
                : RowData(app, schedule, keys, quantity, cap, token));
            remaining -= data[^1].Lines.Count;
        }
        return ScheduleBalance.Compare(data[0], data.Skip(1).ToList(), keys, basis, Number(args, "max_issues", 100));
    }

    private static ScheduleData InstanceData(ViewSchedule schedule, string[] keys, string? quantity, int cap, CancellationToken token)
    {
        var doc = schedule.Document;
        var d = schedule.Definition;
        if (d.IsMaterialTakeoff || d.IsKeySchedule || (d.CanIncludeLinkedFiles() && d.IncludeLinkedFiles))
            throw new ArgumentException($"Use basis=rows for {schedule.Name}. Local instances are not equivalent to these schedule rows.");
        var fields = keys.Select(k => ScheduleColumnByName(d, k)).ToArray();
        var amount = quantity == null ? null : ScheduleColumnByName(d, quantity);
        if (amount?.FieldType == ScheduleFieldType.Count) amount = null;
        var spec = amount?.GetSpecTypeId().TypeId ?? "count";
        Parameter? Read(Element e, ScheduleField field)
        {
            var owner = field.FieldType switch
            {
                ScheduleFieldType.Instance or ScheduleFieldType.Views or ScheduleFieldType.Sheets => e,
                ScheduleFieldType.ElementType => doc.GetElement(e.GetTypeId()),
                ScheduleFieldType.FromRoom => (e as FamilyInstance)?.FromRoom,
                ScheduleFieldType.ToRoom => (e as FamilyInstance)?.ToRoom,
                ScheduleFieldType.Room => (e as FamilyInstance)?.Room,
                ScheduleFieldType.ProjectInfo => doc.ProjectInformation,
                _ => throw new ArgumentException($"Field {field.GetName()} requires basis=rows.")
            };
            if (owner == null) return null;
            var id = field.ParameterId;
            return id.Value < -1 ? owner.get_Parameter((BuiltInParameter)id.Value)
                : doc.GetElement(id) is ParameterElement p ? owner.get_Parameter(p.GetDefinition()) : null;
        }
        using var collector = new FilteredElementCollector(doc, schedule.Id);
        var rows = new List<ScheduleLine>();
        foreach (var e in collector.WhereElementIsNotElementType())
        {
            token.ThrowIfCancellationRequested();
            if (rows.Count >= cap) throw new ArgumentException("Schedule limit exceeded. Narrow the selection. No partial comparison.");
            var key = fields.Select(f => Read(e, f) is Parameter p ? ParameterGroup([p]).Value?.Trim() ?? "" : "").ToArray();
            double value = 1;
            if (amount != null)
            {
                if (Read(e, amount) is not Parameter p || !p.HasValue || Raw(p) is not (double or int))
                    throw new ArgumentException($"No numeric {quantity} on element {e.Id.Value}. Use basis=rows for displayed quantities.");
                value = Convert.ToDouble(Raw(p), CultureInfo.InvariantCulture);
            }
            rows.Add(new(key, value, e.Id.Value, null));
        }
        return new(schedule.Id.Value, schedule.Name, spec, rows);
    }

    // Read formatted data on an unplaced temporary copy. Remove display-only
    // headers and totals by definition, never by guessing which text is a label.
    private static ScheduleData RowData(UIApplication app, ViewSchedule original, string[] keys, string? quantity, int cap, CancellationToken token)
    {
        var ui = app.ActiveUIDocument;
        var doc = ui.Document;
        if (doc.IsReadOnly || doc.IsModifiable || !original.CanViewBeDuplicated(ViewDuplicateOption.Duplicate))
            throw new InvalidOperationException("Row comparison needs a writable document and a duplicable schedule.");
        var selection = ui.Selection.GetElementIds().Select(i => i.Value).ToArray();
        using var group = new TransactionGroup(doc, "RevitMCP inspect formatted quantities");
        ScriptEdits.Expect(group.Start(), TransactionStatus.Started);
        try
        {
            ViewSchedule schedule = null!;
            new ScriptEdits().Apply(app, doc, "RevitMCP comparison table", () =>
            {
                schedule = (ViewSchedule)doc.GetElement(original.Duplicate(ViewDuplicateOption.Duplicate));
                schedule.ViewTemplateId = ElementId.InvalidElementId;
                var definition = schedule.Definition;
                definition.ShowTitle = definition.ShowHeaders = definition.ShowGrandTotal = false;
                for (int i = 0; i < definition.GetSortGroupFieldCount(); i++)
                {
                    var sort = definition.GetSortGroupField(i);
                    sort.ShowHeader = sort.ShowFooter = sort.ShowBlankLine = false;
                    definition.SetSortGroupField(i, sort);
                }
            }, token);
            var d = schedule.Definition;
            var visible = d.GetFieldOrder().Where(k => !d.GetField(k).IsHidden).ToList();
            using var table = schedule.GetTableData();
            using var body = table.GetSectionData(SectionType.Body);
            if (visible.Count != body.NumberOfColumns) throw new InvalidOperationException("Schedule columns do not match the available fields.");
            int Index(ScheduleField f)
            {
                int n = visible.FindIndex(k => k.IntegerValue == f.FieldId.IntegerValue);
                if (n < 0) throw new ArgumentException($"Show {f.GetName()} before comparing formatted values.");
                return body.FirstColumnNumber + n;
            }
            var columns = keys.Select(k => Index(ScheduleColumnByName(d, k))).ToArray();
            var amount = quantity == null ? null : ScheduleColumnByName(d, quantity);
            if (!d.IsItemized && amount == null) throw new ArgumentException("Specify quantity_field for grouped schedules.");
            int index = amount == null ? -1 : Index(amount);
            var spec = amount?.GetSpecTypeId();
            var rows = new List<ScheduleLine>();
            var units = doc.GetUnits();
            for (int r = body.FirstRowNumber; r < body.FirstRowNumber + body.NumberOfRows; r++)
            {
                token.ThrowIfCancellationRequested();
                string TextAt(int col) => schedule.GetCellText(SectionType.Body, r, col).Trim();
                var cells = columns.Select(TextAt).ToArray();
                if (cells.All(string.IsNullOrEmpty) && Enumerable.Range(body.FirstColumnNumber, body.NumberOfColumns).All(i => TextAt(i).Length == 0))
                    continue;
                if (rows.Count >= cap) throw new ArgumentException("Too many rows for a complete comparison.");
                double value = 1;
                if (amount != null)
                {
                    string raw = TextAt(index);
                    if (!(UnitUtils.IsMeasurableSpec(spec) && UnitFormatUtils.TryParse(units, spec, raw, out value))
                        && !double.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
                        throw new ArgumentException($"Cannot interpret quantity '{raw}' in {original.Name} at row {r}. No partial comparison.");
                }
                rows.Add(new(cells, value, null, r));
            }
            return new(original.Id.Value, original.Name, amount == null || amount.FieldType == ScheduleFieldType.Count ? "count" : spec!.TypeId, rows);
        }
        finally
        {
            ScriptEdits.Expect(group.RollBack(), TransactionStatus.RolledBack);
            WorkingView.RestoreSelection(ui, selection);
        }
    }
}
