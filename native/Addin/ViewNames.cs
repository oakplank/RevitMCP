using System.Text.Json;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Keep actual words. A level name and number sequence can repeat across
    // disciplines, but e.g. "Key Plan" and "Site Plan" are different patterns.
    private static object ViewNames(Document doc, JsonElement args, bool suggestions)
    {
        string? kind = Text(args, "view_type"), query = Text(args, "name_contains");
        using var collector = new FilteredElementCollector(doc);
        var all = collector.OfClass(typeof(View)).Cast<View>().Where(v => !v.IsTemplate && v is not ViewSheet)
            .ToArray();
        var used = all.Select(v => v.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var digit = new Regex(@"[0-9]+", RegexOptions.CultureInvariant);
        static string Key(string s) => Regex.Replace(s.ToUpperInvariant(), @"[\s._–—\-]+", "");
        var rows = all.Where(v => (kind == null || v.ViewType.ToString().Equals(kind, StringComparison.OrdinalIgnoreCase))
                && Contains(v.Name, query))
            .Select(v =>
            {
                string name = v.Name, level = v.GenLevel?.Name ?? "";
                if (level.Length > 0 && name.StartsWith(level, StringComparison.OrdinalIgnoreCase) &&
                    (level.Length == name.Length || !char.IsLetterOrDigit(name[level.Length])))
                    name = "{level}" + name[level.Length..];
                else level = "";
                var pattern = digit.Replace(name, "{n}");
                var numbers = digit.Matches(name).Select(m => m.Value).ToArray();
                return new { Id = v.Id.Value, v.Name, Kind = v.ViewType.ToString(), Pattern = pattern, Level = level, Numbers = numbers };
            }).OrderBy(r => r.Id).ToArray();
        int threshold = Number(args, "min_group_size", 2);
        var groups = rows.GroupBy(r => (r.Kind, Shape: Key(r.Pattern))).Select(g => new
        {
            g.Key.Kind, Rows = g.ToArray(),
            Patterns = g.GroupBy(r => r.Pattern).OrderByDescending(c => c.Count()).ThenBy(c => c.Key, StringComparer.Ordinal).ToArray()
        }).OrderByDescending(g => g.Rows.Length).ToArray();
        List<object> output = [];
        foreach (var group in groups)
        {
            var first = group.Patterns[0];
            bool consensus = first.Count() >= threshold && first.Count() * 2 > group.Rows.Length;
            if (!suggestions)
            {
                output.Add(new
                {
                    view_type = group.Kind, count = group.Rows.Length, pattern = first.Key, consensus,
                    variant_count = group.Patterns.Length, examples = group.Rows.Take(5).Select(v => new { id = v.Id, name = v.Name })
                });
                continue;
            }
            if (!consensus) continue;
            foreach (var row in group.Rows.Where(r => r.Pattern != first.Key))
            {
                int index = 0;
                if (Regex.Matches(first.Key, @"\{n\}").Count != row.Numbers.Length) continue;
                string name = Regex.Replace(first.Key, @"\{n\}", _ => row.Numbers[index++]).Replace("{level}", row.Level);
                if (!name.Equals(row.Name, StringComparison.OrdinalIgnoreCase) && !used.Add(name)) continue;
                output.Add(new
                {
                    view_id = row.Id, current = row.Name, suggested = name, supporting_views = first.Count(), group_size = group.Rows.Length
                });
            }
        }
        return Page(args, suggestions ? "suggestions" : "patterns", output, i => i, 50);
    }
}
