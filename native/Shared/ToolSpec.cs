using System.Text.Json;

namespace RevitMCP;

internal sealed record ToolSpec(string Name, string Description, string Schema, Action<JsonElement>? CheckArguments = null)
{
    public JsonElement Input { get; } = JsonSerializer.Deserialize<JsonElement>(Schema);

    public void Validate(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Tool arguments must be a JSON object.");
        ValidateValue(arguments, Input, "arguments");
        CheckArguments?.Invoke(arguments);
    }

    // Check our input schema vocabulary on both sides of the pipe. Handlers
    // can also check the current model after these argument checks.
    internal static void ValidateValue(JsonElement value, JsonElement spec, string path,
        Func<JsonElement, JsonElement, bool>? templateInput = null)
    {
        // A library can declare an input where a typed value will be bound.
        // Requests always use the ordinary validator after binding.
        if (templateInput?.Invoke(value, spec) == true) return;
        if (spec.TryGetProperty("type", out var type))
        {
            bool Matches(string? kind) => kind switch
            {
                "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
                "number" => value.ValueKind == JsonValueKind.Number && double.IsFinite(value.GetDouble()),
                "object" => value.ValueKind == JsonValueKind.Object,
                "string" => value.ValueKind == JsonValueKind.String,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "array" => value.ValueKind == JsonValueKind.Array,
                "null" => value.ValueKind == JsonValueKind.Null,
                _ => false
            };
            bool valid = type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Any(t => Matches(t.GetString())) : Matches(type.GetString());
            if (!valid) throw new ArgumentException($"{path} must be {type}.");
        }
        if (spec.TryGetProperty("enum", out var choices)
            && !choices.EnumerateArray().Any(item => value.ValueKind == JsonValueKind.String && item.ValueEquals(value.GetString())))
            throw new ArgumentException($"{path} must be one of {choices}.");
        void Bound(double number, string min, string max)
        {
            if (spec.TryGetProperty(min, out var low) && number < low.GetDouble())
                throw new ArgumentException($"{path} requires {min} {low}.");
            if (spec.TryGetProperty(max, out var high) && number > high.GetDouble())
                throw new ArgumentException($"{path} exceeds {max} {high}.");
        }
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                bool fixedKeys = spec.TryGetProperty("properties", out var properties);
                bool map = spec.TryGetProperty("additionalProperties", out var itemSchema) && itemSchema.ValueKind == JsonValueKind.Object;
                if (!fixedKeys && !map) break;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var field in value.EnumerateObject())
                {
                    if (!seen.Add(field.Name)) throw new ArgumentException($"Duplicate {path}.{field.Name}.");
                    if (fixedKeys && properties.TryGetProperty(field.Name, out var property))
                        ValidateValue(field.Value, property, $"{path}.{field.Name}", templateInput);
                    else if (map)
                        ValidateValue(field.Value, itemSchema, $"{path}.{field.Name}", templateInput);
                    else throw new ArgumentException($"Unknown {path}.{field.Name}.");
                }
                Bound(seen.Count, "minProperties", "maxProperties");
                if (spec.TryGetProperty("required", out var required))
                    foreach (var key in required.EnumerateArray())
                        if (!seen.Contains(key.GetString()!)) throw new ArgumentException($"Missing {path}.{key}.");
                break;
            case JsonValueKind.Array:
                Bound(value.GetArrayLength(), "minItems", "maxItems");
                if (spec.TryGetProperty("items", out var items))
                {
                    int i = 0;
                    foreach (var item in value.EnumerateArray()) ValidateValue(item, items, $"{path}[{i++}]", templateInput);
                }
                break;
            case JsonValueKind.Number:
                Bound(value.GetDouble(), "minimum", "maximum");
                break;
            case JsonValueKind.String:
                Bound(value.GetString()!.Length, "minLength", "maxLength");
                break;
        }
    }
}
