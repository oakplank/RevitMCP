using System.Text.Json;

namespace RevitMCP.Addin;

internal sealed record ScheduleLine(string[] Key, double Quantity, long? ElementId, int? Row);
internal sealed record ScheduleData(long Id, string Name, string Spec, List<ScheduleLine> Lines);

internal static class ScheduleBalance
{
    // Key parts stay separate. Joining on a delimiter can conflate distinct
    // assembly numbers, e.g. ["A|B","C"] and ["A","B|C"].
    internal static object Compare(ScheduleData overall, List<ScheduleData> releases, string[] keys, string basis, int limit)
    {
        if (releases.Any(r => r.Spec != overall.Spec))
            throw new ArgumentException("The quantity fields have different specifications. Convert them to a common measure first.");
        var totals = new Dictionary<string, List<(long Id, ScheduleLine Line)>>(StringComparer.Ordinal);
        List<object> issues = [];
        var counts = new SortedDictionary<string, int>();
        int blanks = 0;
        void Issue(string kind, string[] values, object difference)
        {
            counts[kind] = counts.GetValueOrDefault(kind) + 1;
            if (issues.Count < limit) issues.Add(new { kind, key = values, difference });
        }

        foreach (var schedule in releases.Prepend(overall))
        foreach (var line in schedule.Lines)
        {
            if (!double.IsFinite(line.Quantity)) throw new ArgumentException("Quantity must be finite.");
            if (line.Key.All(string.IsNullOrWhiteSpace))
            {
                ++blanks;
                Issue("blank_key", line.Key, new { schedule_id = schedule.Id, element_id = line.ElementId, row = line.Row });
                continue;
            }
            var key = JsonSerializer.Serialize(line.Key);
            if (!totals.TryGetValue(key, out var group)) totals.Add(key, group = []);
            group.Add((schedule.Id, line));
        }
        foreach (var group in totals.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value))
        {
            var key = group[0].Line.Key;
            var left = group.Where(x => x.Id == overall.Id).ToArray();
            var right = group.Where(x => x.Id != overall.Id).ToArray();
            double a = left.Sum(x => x.Line.Quantity), b = right.Sum(x => x.Line.Quantity);
            var split = right.GroupBy(x => x.Id).ToArray();
            var diff = new
            {
                expected = a, released = b, delta = b - a, overall_rows = left.Length, release_rows = right.Length,
                releases = split.Select(g => new { schedule_id = g.Key, rows = g.Count(), quantity = g.Sum(x => x.Line.Quantity) })
            };
            if (left.Length == 0) Issue("unexpected_key", key, diff);
            else if (right.Length == 0) Issue("missing_key", key, diff);
            else if (Math.Abs(a - b) > 1e-8 * Math.Max(1, Math.Max(Math.Abs(a), Math.Abs(b)))) Issue("quantity_mismatch", key, diff);
            if (basis == "instances")
            {
                // An equal total can still contain the wrong elements.
                var expected = left.Select(x => x.Line.ElementId!.Value).ToHashSet();
                var released = right.Select(x => x.Line.ElementId!.Value).ToHashSet();
                if (left.Length > 0 && right.Length > 0 && !expected.SetEquals(released))
                    Issue("membership_mismatch", key, new
                    {
                        missing = expected.Except(released).Order().Take(100), extra = released.Except(expected).Order().Take(100),
                        missing_count = expected.Except(released).Count(), extra_count = released.Except(expected).Count()
                    });
                foreach (var repeated in right.GroupBy(x => x.Line.ElementId).Where(g => g.Count() > 1))
                    Issue("overlapping_releases", key, new { element_id = repeated.Key, schedule_ids = repeated.Select(x => x.Id) });
            }
            else if (split.Length > 1) Issue("key_in_multiple_releases", key, diff);
        }
        static object Overview(ScheduleData d) => new { schedule_id = d.Id, name = d.Name, rows = d.Lines.Count, quantity = d.Lines.Sum(l => l.Quantity) };
        int total = counts.Values.Sum();
        return new
        {
            status = "success", basis, key_fields = keys, quantity_spec = overall.Spec,
            overall = Overview(overall), releases = releases.Select(Overview), keys_checked = totals.Count,
            complete = blanks == 0, matches = total == 0 && overall.Lines.Count > 0,
            issue_count = total, issue_counts = counts, issues, truncated = total > issues.Count,
            note = basis == "rows" ? "Display rounding applies. Repeated release keys need review. Row comparisons cannot establish element identity."
                : "Compared local Revit element IDs and quantities in internal units."
        };
    }
}
