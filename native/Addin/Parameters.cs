using System.Globalization;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static object? Raw(Parameter p) => !p.HasValue ? null : p.StorageType switch
    {
        StorageType.Double => p.AsDouble(),
        StorageType.Integer => p.AsInteger(),
        StorageType.String => p.AsString(),
        StorageType.ElementId => p.AsElementId().Value,
        _ => null
    };

    private static string? BuiltInKey(Parameter p) => p.Definition is InternalDefinition d && d.BuiltInParameter != BuiltInParameter.INVALID
        ? d.BuiltInParameter.ToString() : null;

    private static string ParameterKey(Parameter p) =>
        BuiltInKey(p) ?? (p.IsShared ? p.GUID.ToString() : $"id:{p.Id.Value}");

    // Several built-in names can denote one ID (for example DOOR_WIDTH and GENERIC_WIDTH).
    // Match the ID and keep the key Revit reports for the actual owner.
    private static long? ParameterSelectorId(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (name.StartsWith("id:", StringComparison.OrdinalIgnoreCase) && long.TryParse(name.AsSpan(3), out var id)) return id;
        if (!name.Contains(',') && Enum.TryParse<BuiltInParameter>(name, out var key) && key != BuiltInParameter.INVALID && Enum.IsDefined(key))
            return (long)key;
        return null;
    }

    private static BuiltInParameter? NativeParameter(long id) => id is < 0 and >= int.MinValue &&
        id != (long)BuiltInParameter.INVALID && Enum.IsDefined((BuiltInParameter)id) ? (BuiltInParameter)id : null;

    private static IEnumerable<Parameter> AvailableParameters(Element owner, long[] requested)
    {
        var fields = owner.Parameters.Cast<Parameter>();
        if (requested.Length == 0) return fields;
        // Computed parameters can be readable by key but absent from Parameters.
        var result = fields.ToList();
        foreach (long id in requested)
            if (NativeParameter(id) is { } key && !result.Any(p => p.Id.Value == id) &&
                owner.get_Parameter(key) is { HasValue: true } value)
                result.Add(value);
        return result;
    }

    private static ArgumentException AmbiguousParameter(string name, IList<Parameter> matches)
    {
        var keys = string.Join(", ", matches.Take(8).Select(ParameterKey));
        return new ArgumentException($"Ambiguous parameter '{name}' on {matches[0].Element.Id.Value}. Choose a key from list_element_parameters. Matches: {keys}{(matches.Count > 8 ? ", ..." : "")}.");
    }

    private static object ParameterList(Document doc, JsonElement args)
    {
        var element = doc.GetElement(new ElementId(ParseId(args.GetProperty("element_id"))))
            ?? throw new ArgumentException("Element not found.");
        List<Element> owners = [element];
        if (Flag(args, "include_type_parameters") && element is not ElementType &&
            doc.GetElement(element.GetTypeId()) is ElementType type) owners.Add(type);
        var search = Text(args, "name_contains");
        long? selector = ParameterSelectorId(search);
        var rows = owners.SelectMany(e => AvailableParameters(e, selector is long id ? [id] : [])
            .Where(p => (p.Id.Value == selector || Contains(p.Definition.Name, search) || Contains(ParameterKey(p), search))
                && (!Flag(args, "writable_only") || !p.IsReadOnly)
                && (!Flag(args, "populated_only") || ParameterGroup([p]).State == "value"))
            .OrderBy(p => p.Definition.Name).ThenBy(p => p.Id.Value).Select(p => (Owner: e, Param: p))).ToArray();
        return Page(args, "parameters", rows, r => new
        {
            owner_id = r.Owner.Id.Value, name = r.Param.Definition.Name,
            key = ParameterKey(r.Param),
            guid = r.Param.IsShared ? r.Param.GUID.ToString() : null,
            property = ParameterValues([r.Param], r.Owner is ElementType)
        });
    }

    private static Parameter? UniqueParameter(Element e, string name, bool required = true)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Provide a nonblank parameter name.");
        var matches = FindParameter(e, name);
        if (matches.Count > 1)
            throw AmbiguousParameter(name, matches);
        return matches.Count == 1 ? matches[0] : !required ? null :
            throw new ArgumentException($"Parameter '{name}' missing on {e.Id.Value}. Inspect list_element_parameters for the exact owner and key.");
    }

    private static ForgeTypeId DisplayUnit(string unit) => unit switch
    {
        "mm" => UnitTypeId.Millimeters, "cm" => UnitTypeId.Centimeters, "m" => UnitTypeId.Meters,
        "in" => UnitTypeId.Inches, "ft" => UnitTypeId.Feet, "m2" => UnitTypeId.SquareMeters,
        "ft2" => UnitTypeId.SquareFeet, "m3" => UnitTypeId.CubicMeters, "ft3" => UnitTypeId.CubicFeet,
        "deg" => UnitTypeId.Degrees, "rad" => UnitTypeId.Radians,
        _ => throw new ArgumentException("Supply a supported measurement unit or internal.")
    };

    private static ForgeTypeId CheckedUnit(ForgeTypeId spec, string unit)
    {
        var units = DisplayUnit(unit);
        if (!UnitUtils.IsMeasurableSpec(spec) || !UnitUtils.IsValidUnit(spec, units))
            throw new ArgumentException($"Unit {unit} cannot be used with {spec.TypeId}.");
        return units;
    }

    private static double Measure(Document doc, ForgeTypeId spec, JsonElement value, string? unit)
    {
        if (unit == null) throw new ArgumentException("A double needs a unit. Use display for formatted text or internal for Revit's raw number.");
        if (unit == "display")
        {
            if (value.ValueKind == JsonValueKind.String && UnitUtils.IsMeasurableSpec(spec) &&
                UnitFormatUtils.TryParse(doc.GetUnits(), spec, value.GetString(), out double parsed) && double.IsFinite(parsed))
                return parsed;
            throw new ArgumentException("Cannot parse that displayed measurement in this project.");
        }
        if (value.ValueKind != JsonValueKind.Number) throw new ArgumentException("Use a JSON number with the selected unit.");
        if (unit == "internal") return value.GetDouble();
        return UnitUtils.ConvertToInternalUnits(value.GetDouble(), CheckedUnit(spec, unit));
    }

    private static object ParseParameter(Parameter p, JsonElement input)
    {
        var value = input.GetProperty("new_value");
        string? unit = Text(input, "unit");
        if (unit != null && p.StorageType != StorageType.Double) throw new ArgumentException("Only double parameters accept unit.");
        switch (p.StorageType)
        {
            case StorageType.String when value.ValueKind == JsonValueKind.String: return value.GetString()!;
            case StorageType.Double: return Measure(p.Element.Document, p.Definition.GetDataType(), value, unit);
            case StorageType.Integer:
                if (value.ValueKind is JsonValueKind.True or JsonValueKind.False && p.Definition.GetDataType() == SpecTypeId.Boolean.YesNo)
                    return value.GetBoolean() ? 1 : 0;
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) &&
                    (p.Definition.GetDataType() != SpecTypeId.Boolean.YesNo || n is 0 or 1)) return n;
                break;
            case StorageType.ElementId:
                long id = ParseId(value);
                if (p.Element.Document.GetElement(new ElementId(id)) == null)
                    throw new ArgumentException($"No referenced element {id}.");
                return id;
        }
        throw new ArgumentException($"Supply a {p.StorageType} value for {p.Definition.Name} on {p.Element.Id.Value}.");
    }

    private sealed record ParameterChange(long Owner, Parameter Parameter, object? Old, object Value, string? Source);
    private static bool SameValue(object? a, object? b) =>
        a is double x && b is double y ? Math.Abs(x - y) <= 1e-8 : Equals(a, b);

    // These names and the value before the edit are for local review. They
    // must survive rollback and need not be sent to the client for every row.
    private static string ReviewElement(Element e)
    {
        string category = e.Category?.Name ?? e.GetType().Name;
        if (e is ElementType type) return $"{category} type · {type.FamilyName} {TypeName(type)}";
        string? mark = e.get_Parameter(e is Autodesk.Revit.DB.Architecture.Room
            ? BuiltInParameter.ROOM_NUMBER : BuiltInParameter.ALL_MODEL_MARK)?.AsString();
        return $"{category} {(string.IsNullOrWhiteSpace(mark) ? e.Name : mark)}".Trim();
    }

    private static BimResult WriteParameters(List<ParameterChange> changes, CancellationToken token, int limit,
        Dictionary<string, int>? skipped = null, List<object>? issues = null)
    {
        var seen = new HashSet<(long, long)>();
        var written = new List<ParameterChange>();
        var prior = new List<(string Element, string? Display)>();
        bool writesType = false;
        foreach (var change in changes)
        {
            token.ThrowIfCancellationRequested();
            var p = change.Parameter;
            string label = $"{p.Definition.Name} on element {change.Owner}";
            if (!seen.Add((change.Owner, p.Id.Value))) throw new ArgumentException($"Multiple writes to {label}.");
            if (p.IsReadOnly) throw new InvalidOperationException($"Read-only parameter {label}.");
            if (SameValue(change.Value, change.Old)) continue;
            writesType |= p.Element is ElementType;
            if (prior.Count < ReviewRows.Limit)
                prior.Add((ReviewElement(p.Element), p.StorageType == StorageType.String ? null : ParameterGroup([p]).Value));
            bool ok = change.Value switch
            {
                int n => p.Set(n), long id => p.Set(new ElementId(id)), double x => p.Set(x), string s => p.Set(s),
                _ => throw new ArgumentException($"Unsupported storage for {label}.")
            };
            if (!ok) throw new InvalidOperationException($"Revit refused {label}.");
            written.Add(change);
        }
        var result = new List<object>();
        var review = new List<object>();
        object Review(ReviewRows budget)
        {
            int count = budget.Take(review.Count);
            return new
            {
                written = written.Count, unchanged = changes.Count - written.Count, skipped, issues, writes_type = writesType,
                updates = review.Take(count), truncated = count < written.Count
            };
        }
        object Report(int rows) => new
        {
            written = written.Count, unchanged = changes.Count - written.Count, skipped, issues, writes_type = writesType,
            updates = result.Take(rows), truncated = rows < written.Count
        };
        object Read()
        {
            result.Clear();
            review.Clear();
            foreach (var change in written)
            {
                token.ThrowIfCancellationRequested();
                var p = change.Parameter;
                object? measured = Raw(p);
                if (!SameValue(change.Value, measured) && !(change.Value is "" && measured == null))
                    throw new InvalidOperationException($"Readback mismatch for {p.Definition.Name} on {change.Owner}. Rolled back.");
                if (result.Count >= limit && review.Count >= prior.Count) continue;
                var display = ParameterGroup([p]).Value;
                if (result.Count < limit)
                    result.Add(new { element_id = change.Owner, parameter_name = p.Definition.Name, parameter_id = p.Id.Value,
                        source = change.Source, before = change.Old, after = measured, display_value = display });
                if (review.Count < prior.Count)
                {
                    var was = prior[review.Count];
                    review.Add(new { element_id = change.Owner, element = was.Element, parameter_name = p.Definition.Name,
                        parameter_id = p.Id.Value, source = change.Source, storage = p.StorageType.ToString(),
                        before = change.Old, before_display = was.Display,
                        after = measured, display_value = display });
                }
            }
            return Report(limit);
        }
        return new(Read, written.Select(c => c.Owner).Distinct().ToArray(), Review: Review);
    }

    private static BimResult UpdateParameters(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        List<ParameterChange> changes = [];
        void Propose(ElementId id, JsonElement input)
        {
            token.ThrowIfCancellationRequested();
            var e = session.Document.GetElement(id) ?? throw new ArgumentException($"No element {id.Value}.");
            if (e is ElementType && !Flag(args, "allow_type_edit"))
                throw new ArgumentException($"Type {id.Value} can affect all instances. Specify allow_type_edit=true for a type edit.");
            var p = UniqueParameter(e, Text(input, "parameter_name")!)!;
            object? old = Raw(p);
            if (input.TryGetProperty("expected_value", out var expected))
            {
                bool same = expected.ValueKind switch
                {
                    JsonValueKind.Number when old is double n => SameValue(n, expected.GetDouble()),
                    JsonValueKind.Number when old is int or long => expected.TryGetInt64(out var v) && v == Convert.ToInt64(old),
                    JsonValueKind.True or JsonValueKind.False when old is int i => i == (expected.GetBoolean() ? 1 : 0),
                    JsonValueKind.String => Equals(expected.GetString(), old),
                    JsonValueKind.Null => old == null,
                    _ => false
                };
                if (!same)
                {
                    string note = old is double value
                        ? $"Raw value is {value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}. expected_value uses Revit internal units. unit applies only to new_value."
                        : "Check the raw value with list_element_parameters. Unset (null) and empty text differ.";
                    throw new InvalidOperationException($"Expected value differs for {p.Definition.Name} on {id.Value}. {note}");
                }
            }
            changes.Add(new(id.Value, p, old, ParseParameter(p, input), null));
        }
        if (args.TryGetProperty("updates", out var updates))
            foreach (var input in updates.EnumerateArray()) Propose(new ElementId(ParseId(input.GetProperty("element_id"))), input);
        else
            foreach (var id in RequiredTargets(ui, session, args, token)) Propose(id, args);
        return WriteParameters(changes, token, Number(args, "max_results", args.TryGetProperty("result_handle", out _) ? SetPageSize : 100));
    }

    private static BimResult SyncParameters(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var sources = Names(args, "source_parameters");
        string destination = Text(args, "target_parameter")!;
        string conflict = Text(args, "conflict_policy") ?? "skip";
        bool overwrite = Text(args, "target_policy") == "overwrite_all";
        var ignored = Names(args, "ignored_source_values").ToHashSet(StringComparer.OrdinalIgnoreCase);
        int limit = Number(args, "max_results", args.TryGetProperty("result_handle", out _) ? SetPageSize : 100);
        List<ParameterChange> changes = [];
        Dictionary<string, int> skipped = [];
        List<object> issues = [];
        foreach (var id in RequiredTargets(ui, session, args, token))
        {
            token.ThrowIfCancellationRequested();
            var e = session.Document.GetElement(id);
            if (e is ElementType) throw new ArgumentException("Synchronize instance targets only.");
            void Skip(string reason)
            {
                skipped[reason] = skipped.GetValueOrDefault(reason) + 1;
                if (issues.Count < limit) issues.Add(new { element_id = id.Value, reason });
            }
            var target = UniqueParameter(e, destination, false);
            if (target == null) { Skip("missing_target"); continue; }
            if (target.IsReadOnly) { Skip("read_only"); continue; }
            if (!overwrite && ParameterGroup([target]).State == "value") { Skip("populated"); continue; }
            var type = Flag(args, "include_type_parameters") ? session.Document.GetElement(e.GetTypeId()) : null;
            List<(string Name, object Value)> choices = [];
            foreach (string name in sources)
            {
                var p = UniqueParameter(e, name, false) ?? (type == null ? null : UniqueParameter(type, name, false));
                if (p == null || ParameterGroup([p]).Value is not string text || ignored.Contains(text.Trim())) continue;
                if (target.StorageType == StorageType.String) choices.Add((name, text));
                else if (p.StorageType == target.StorageType && p.Definition.GetDataType() == target.Definition.GetDataType())
                    choices.Add((name, Raw(p)!));
                else throw new ArgumentException($"Incompatible source {name} and target {destination} on {id.Value}.");
            }
            if (choices.Count == 0) { Skip("no_source"); continue; }
            if (choices.Skip(1).Any(c => !SameValue(c.Value, choices[0].Value)))
            {
                if (conflict == "error") throw new InvalidOperationException($"Conflicting source values for {id.Value}.");
                if (conflict == "skip") { Skip("conflict"); continue; }
            }
            changes.Add(new(id.Value, target, Raw(target), choices[0].Value, choices[0].Name));
        }
        return WriteParameters(changes, token, limit, skipped, issues);
    }
}
