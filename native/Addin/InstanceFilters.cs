using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    // Both the count and the drill-down use the same conditions. Keep type
    // lookup and unit conversion caches local to a single read.
    private static Func<Element, bool>? Conditions(Document doc, JsonElement args)
    {
        bool? phases = args.TryGetProperty("has_phase_parameters", out var field) ? field.GetBoolean() : null;
        if (!args.TryGetProperty("conditions", out var rows))
            return phases.HasValue ? e => e.HasPhases() == phases : null;
        bool any = Text(args, "match") == "any";
        var tests = rows.EnumerateArray().Select(row => Condition(doc, row)).ToArray();
        return element =>
        {
            if (phases.HasValue && element.HasPhases() != phases) return false;
            bool result = !any;
            foreach (var test in tests)
            {
                // Evaluate every test so an incompatible unit cannot hide behind
                // a successful match on another field.
                if (any) result |= test(element);
                else result &= test(element);
            }
            return result;
        };
    }

    private static Func<Element, bool> Condition(Document doc, JsonElement row)
    {
        var name = Text(row, "parameter_name")!;
        var source = Text(row, "source") ?? "auto";
        var op = Text(row, "operator")!;
        var unit = Text(row, "unit");
        row.TryGetProperty("value", out var value);
        string? text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var comparison = Flag(row, "case_sensitive") ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var converted = new Dictionary<string, double>();
        var typeCache = new Dictionary<ElementId, bool>();
        bool Test(IList<Parameter> fields)
        {
            if (unit == null)
            {
                var key = ParameterGroup(fields);
                if (op is "blank" or "missing" or "ambiguous") return key.State == op;
                if (key.State != "value" || key.Value == null) return false;
                return op switch
                {
                    "populated" => true,
                    "contains" => key.Value.Contains(text!, comparison),
                    "starts_with" => key.Value.StartsWith(text!, comparison),
                    "ends_with" => key.Value.EndsWith(text!, comparison),
                    "equals" => key.Value.Equals(text, comparison),
                    "not_equals" => !key.Value.Equals(text, comparison),
                    _ => throw new ArgumentException("Invalid text comparison.")
                };
            }
            if (fields.Count == 0) return false;
            if (fields.Count > 1) throw new ArgumentException($"Ambiguous parameter '{name}'. Use a built-in key, GUID or id:<parameter_id>.");
            var field = fields[0];
            double actual, expected;
            if (field.StorageType == StorageType.Double)
            {
                var spec = field.Definition.GetDataType();
                if (!converted.TryGetValue(spec.TypeId, out expected))
                    converted[spec.TypeId] = expected = Measure(doc, spec, value, unit);
                if (!field.HasValue) return false;
                actual = field.AsDouble();
            }
            else if (field.StorageType == StorageType.Integer && unit == "internal")
            {
                if (!field.HasValue) return false;
                actual = field.AsInteger();
                expected = value.GetDouble();
            }
            else throw new ArgumentException($"Cannot compare {name} ({field.StorageType}) using {unit}. Check list_element_parameters.");
            bool equal = Math.Abs(actual - expected) <= 1e-9;
            return op switch
            {
                "equals" => equal, "not_equals" => !equal,
                "gt" => !equal && actual > expected, "gte" => equal || actual > expected,
                "lt" => !equal && actual < expected, "lte" => equal || actual < expected,
                _ => throw new ArgumentException("Invalid numeric comparison.")
            };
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
