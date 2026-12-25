using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Display-name predicates can use identical text from more than one
    // parameter. Never pick the first field when the values disagree.
    private static GroupKey TextForComparison(IList<Parameter> fields, string name)
    {
        if (fields.Count < 2) return ParameterGroup(fields);
        var key = ParameterGroup([fields[0]]);
        for (int i = 1; i < fields.Count; i++)
            if (ParameterGroup([fields[i]]) != key) throw AmbiguousParameter(name, fields);
        return key;
    }

    internal readonly record struct Comparison(bool Pass, string? State = null)
    {
        public static implicit operator Comparison(bool pass) => new(pass);
    }

    // A stored-set refinement and a fresh filter must treat absent values
    // alike. In particular, a blank value does not satisfy not_equals.
    private static Comparison CompareText(GroupKey key, string op, string[] values, StringComparison comparison)
    {
        if (op == "blank_or_missing") return key.State is "blank" or "missing";
        if (op == "ambiguous") return key.State == op;
        if (op is "blank" or "missing")
            return new(key.State == op, key.State is "value" || key.State == op ? null : key.State);
        if (op == "populated") return key.State == "value";
        if (key.State != "value" || key.Value == null) return new(false, key.State);

        foreach (var value in values)
        {
            bool matches = op switch
            {
                "contains" => key.Value.Contains(value, comparison),
                "starts_with" => key.Value.StartsWith(value, comparison),
                "ends_with" => key.Value.EndsWith(value, comparison),
                "equals" or "not_equals" => key.Value.Equals(value, comparison),
                _ => throw new ArgumentException("Invalid text comparison.")
            };
            if (matches) return op != "not_equals";
        }
        return op == "not_equals";
    }

    // Count actual matches rather than assuming the whole query is in
    // the main model. Keep linked option IDs distinct from host edit IDs.
    internal sealed class DesignScope(Document doc)
    {
        private readonly Dictionary<long, int> counts = [];
        private int main, alternatives;

        internal void Add(Element element)
        {
            if (element.DesignOption is not { } option) { main++; return; }
            counts[option.Id.Value] = counts.GetValueOrDefault(option.Id.Value) + 1;
            if (!option.IsPrimary) alternatives++;
        }

        internal void Report(Dictionary<string, object?> output, bool linked = false)
        {
            if (counts.Count == 0) return;
            output["design_option_scope"] = new
            {
                main_model_count = main, non_primary_count = alternatives,
                total = counts.Count, truncated = counts.Count > SetPageSize,
                options = counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(SetPageSize).Select(p =>
                {
                    var option = (DesignOption)doc.GetElement(new ElementId(p.Key));
                    return new Dictionary<string, object>
                    {
                        [linked ? "linked_design_option_id" : "id"] = p.Key, ["name"] = option.Name,
                        ["primary"] = option.IsPrimary, ["count"] = p.Value
                    };
                }).ToArray()
            };
        }
    }

    // Scope metadata describes all matches, including count-only queries.
    // Sample IDs in the exclusions are never added to the editable set.
    internal sealed record SetExclusion(string parameter_name, string state, int count, long example_id, bool rechecked);

    internal sealed class QueryCoverage(Document doc, JsonElement args, bool exclusionsOnly = false)
    {
        private readonly Dictionary<(int Index, string State, bool Included), (int Count, List<long> Ids)> counts = [];
        private readonly Dictionary<long, (int Count, long Example)> creation = [];
        private int demolished, noPhase, multipleFields;
        private readonly List<long> multipleSamples = [];
        private readonly SortedSet<int> multipleConditions = [];
        private readonly Dictionary<string, (int Count, long Example)> duplicates = [];
        internal InstanceScope Scope { get; } = new(doc, args);
        private readonly DesignScope? options = exclusionsOnly ? null : Options(doc, args);
        internal bool CheckScope => CheckPhases || options != null;
        private bool CheckPhases { get; } = !exclusionsOnly && !args.TryGetProperty("phase_id", out _) && doc.Phases.Size > 1;

        private static DesignScope? Options(Document doc, JsonElement args)
        {
            if (Flag(args, "main_model_only")) return null;
            using var query = new FilteredElementCollector(doc);
            return query.OfClass(typeof(DesignOption)).FirstElementId() == ElementId.InvalidElementId ? null : new(doc);
        }

        internal void Include(Element element)
        {
            options?.Add(element);
            if (!CheckPhases) return;
            if (!element.HasPhases() || IdValue(element.CreatedPhaseId) is not long id) { noPhase++; return; }
            if (element.DemolishedPhaseId != ElementId.InvalidElementId) demolished++;
            var (count, first) = creation.GetValueOrDefault(id);
            creation[id] = (count + 1, count == 0 ? element.Id.Value : first);
        }

        internal void MultipleFields(long id, Comparison[] results)
        {
            multipleFields++;
            if (multipleSamples.Count < 3) multipleSamples.Add(id);
            for (int i = 0; i < results.Length; i++)
                if (!results[i].Pass) multipleConditions.Add(i);
        }

        internal void AmbiguousGroup(string name, long id)
        {
            var (count, first) = duplicates.GetValueOrDefault(name);
            duplicates[name] = (count + 1, count == 0 ? id : first);
        }

        internal void Record(int index, string state, long id, bool included = false)
        {
            var key = (index, state, included);
            if (!counts.TryGetValue(key, out var bucket)) bucket = (0, []);
            if (bucket.Ids.Count < 3) bucket.Ids.Add(id);
            counts[key] = (bucket.Count + 1, bucket.Ids);
        }

        // Keep one example per reason for edit review. Two conditions can
        // exclude the same element, so these counts must never be added.
        internal IEnumerable<SetExclusion> Exclusions()
        {
            foreach (var ((index, state, included), (count, ids)) in counts)
            {
                if (included) continue;
                var field = args.TryGetProperty("conditions", out var rows) ? rows[index] : args;
                yield return new(Text(field, "parameter_name")!, state, count, ids[0], exclusionsOnly);
            }
            foreach (var (name, (count, example)) in duplicates)
                yield return new(name, "ambiguous", count, example, exclusionsOnly);
            if (multipleFields > 0)
                yield return new("multiple fields", "multiple", multipleFields, multipleSamples[0], exclusionsOnly);
        }

        internal void Report(Dictionary<string, object?> output)
        {
            bool linked = args.TryGetProperty("link_instance_id", out _);
            Scope.Report(output, linked);
            options?.Report(output, linked);
            if (multipleFields > 0)
                output["multiple_field_exclusions"] = new Dictionary<string, object>
                {
                    ["count"] = multipleFields, ["condition_indices"] = multipleConditions,
                    [linked ? "sample_linked_ids" : "sample_ids"] = multipleSamples,
                    ["hint"] = "These additional elements failed checks on several fields. Inspect the samples before changing filters."
                };
            if (duplicates.Count > 0)
                output["where_exclusions"] = duplicates.Select(pair => new Dictionary<string, object>
                {
                    ["parameter_name"] = pair.Key, ["state"] = "ambiguous", ["count"] = pair.Value.Count,
                    [linked ? "example_linked_id" : "example_id"] = pair.Value.Example,
                    ["hint"] = "Exact groups keep duplicate names separate. Use a unique key or a text condition for matching values."
                }).ToArray();
            if (creation.Count > 1 || demolished > 0)
                output["phase_scope"] = new
                {
                    created = doc.Phases.Cast<Phase>().Where(p => creation.ContainsKey(p.Id.Value)).Select(p =>
                    {
                        var (count, first) = creation[p.Id.Value];
                        return new Dictionary<string, object>
                        {
                            [linked ? "linked_phase_id" : "phase_id"] = p.Id.Value, ["name"] = p.Name, ["count"] = count,
                            [linked ? "example_linked_id" : "example_id"] = first
                        };
                    }).ToArray(),
                    demolished, without_phase = noPhase,
                    hint = "Check phase_id and phase_statuses before using this count for one phase."
                };
            if (counts.Count == 0) return;
            bool multiple = args.TryGetProperty("conditions", out var conditions);
            foreach (var group in counts.GroupBy(p => p.Key.Included))
                output[group.Key ? "matched_zeros" : "condition_exclusions"] = group.Select(item =>
                {
                    var (index, state, _) = item.Key;
                    var condition = multiple ? conditions[index] : args;
                    var row = new Dictionary<string, object>
                    {
                        ["condition_index"] = index, ["parameter_name"] = condition.GetProperty("parameter_name"),
                        ["state"] = state, ["count"] = item.Value.Count,
                        [linked ? "sample_linked_ids" : "sample_ids"] = item.Value.Ids
                    };
                    if (state == "ambiguous")
                        row["hint"] = "Several parameters have this name. Use an exact key from list_element_parameters.";
                    else if (Text(condition, "operator") is "missing" or "blank")
                        row["hint"] = "missing means no parameter. blank means no value. Use blank_or_missing for either.";
                    return row;
                }).ToArray();
        }
    }

    // Both the count and the drill-down use the same conditions. Keep type
    // lookup and unit conversion caches local to a single read.
    private static Func<Element, bool>? Conditions(Document doc, JsonElement args, QueryCoverage? coverage)
    {
        bool? phases = args.TryGetProperty("has_phase_parameters", out var field) ? field.GetBoolean() : null;
        if (!args.TryGetProperty("conditions", out var rows))
            return phases.HasValue ? e => e.HasPhases() == phases : null;
        bool any = Text(args, "match") == "any";
        var fields = rows.EnumerateArray().Select(row => (Text(row, "parameter_name"), Text(row, "source") ?? "auto")).ToArray();
        var tests = rows.EnumerateArray().Select(row => Condition(doc, row)).ToArray();
        var results = new Comparison[tests.Length];
        return element =>
        {
            if (phases.HasValue && element.HasPhases() != phases) return false;
            bool result = !any;
            int firstFailure = -1;
            bool definiteMismatch = false, differentFields = false;
            for (int i = 0; i < tests.Length; i++)
            {
                // Evaluate every test so an incompatible unit cannot hide behind
                // a successful match on another field.
                var match = results[i] = tests[i](element);
                if (any) result |= match.Pass;
                else result &= match.Pass;
                if (match.Pass) continue;
                if (match.State == null) definiteMismatch = true;
                if (firstFailure < 0) firstFailure = i;
                else if (fields[firstFailure] != fields[i]) differentFields = true;
            }
            // One missing field can fail both ends of a range. If separate
            // fields fail an AND, changing one predicate cannot admit the row.
            if (coverage == null || (!any && definiteMismatch)) return result;
            if (!any && differentFields) coverage.MultipleFields(element.Id.Value, results);
            else for (int i = 0; i < results.Length; i++)
                if (results[i].Pass == result && results[i].State is { } state)
                    coverage.Record(i, state, element.Id.Value, result);
            return result;
        };
    }

    private static Func<Element, Comparison> Condition(Document doc, JsonElement row)
    {
        var name = Text(row, "parameter_name")!;
        var source = Text(row, "source") ?? "auto";
        var op = Text(row, "operator")!;
        var unit = Text(row, "unit");
        row.TryGetProperty("value", out var value);
        string[] text = value.ValueKind == JsonValueKind.String ? [value.GetString()!] : [];
        var comparison = Flag(row, "case_sensitive") ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var converted = new Dictionary<string, double>();
        var typeCache = new Dictionary<ElementId, Comparison>();
        Comparison Test(IList<Parameter> fields)
        {
            if (unit == null)
            {
                var key = op is "blank" or "missing" or "ambiguous"
                    ? ParameterGroup(fields) : TextForComparison(fields, name);
                return CompareText(key, op, text, comparison);
            }
            if (fields.Count == 0) return new(false, "missing");
            if (fields.Count > 1) throw AmbiguousParameter(name, fields);
            var field = fields[0];
            double actual, expected;
            if (field.StorageType == StorageType.Double)
            {
                var spec = field.Definition.GetDataType();
                if (!converted.TryGetValue(spec.TypeId, out expected))
                    converted[spec.TypeId] = expected = Measure(doc, spec, value, unit);
                if (!field.HasValue) return new(false, "blank");
                actual = field.AsDouble();
            }
            else if (field.StorageType == StorageType.Integer && unit == "internal")
            {
                if (!field.HasValue) return new(false, "blank");
                actual = field.AsInteger();
                expected = value.GetDouble();
            }
            else throw new ArgumentException($"Cannot compare {name} ({field.StorageType}) using {unit}. Check list_element_parameters.");
            bool equal = Math.Abs(actual - expected) <= 1e-9;
            bool matches = op switch
            {
                "equals" => equal, "not_equals" => !equal,
                "gt" => !equal && actual > expected, "gte" => equal || actual > expected,
                "lt" => !equal && actual < expected, "lte" => equal || actual < expected,
                _ => throw new ArgumentException("Invalid numeric comparison.")
            };
            return new(matches, field.StorageType == StorageType.Double && actual == 0 ? "zero" : null);
        }
        return element =>
        {
            if (source != "type")
            {
                var fields = FindParameter(element, name);
                if (source == "instance" || fields.Count > 0) return Test(fields);
            }
            var id = element.GetTypeId();
            if (typeCache.TryGetValue(id, out var cached)) return cached;
            var type = doc.GetElement(id);
            return typeCache[id] = Test(type == null ? [] : FindParameter(type, name));
        };
    }
}
