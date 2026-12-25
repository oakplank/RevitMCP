using System.Text.Json;

namespace RevitMCP;

// A library is one file chosen by the person launching the bridge. Read it once.
// Tool calls cannot choose files, change the library or introduce new step types.
internal sealed class SavedWorkflow
{
    private static ToolSpec Workflow => BimCatalog.Entries[BimCatalog.Workflow].Tool;
    internal ToolSpec Spec { get; }
    internal JsonElement Steps { get; }
    private readonly bool reportOption;
    internal bool RequiresVerification { get; }
    // The exact form that Load accepts.
    internal Dictionary<string, object> Library => new() { [Spec.Name[9..]] = RequiresVerification ? new { steps = Steps, require_verification = true } : Steps };

    internal static IReadOnlyDictionary<string, SavedWorkflow> Load(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is 0 or > Protocol.RequestLimit)
            throw new ArgumentException("Use a nonempty workflow file up to 512 KiB.");
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        var root = Protocol.ParseMessage(bytes.AsSpan().StartsWith("\uFEFF"u8) ? bytes[3..] : bytes);
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() is < 1 or > 64)
            throw new ArgumentException("Supply a JSON object of 1 to 64 named workflows.");
        var result = new Dictionary<string, SavedWorkflow>();
        foreach (var pair in root.EnumerateObject())
        {
            var value = pair.Value;
            bool guarded = value.ValueKind == JsonValueKind.Object;
            if (guarded && (value.EnumerateObject().Count() != 2 || !value.TryGetProperty("steps", out _) ||
                !value.TryGetProperty("require_verification", out var check) || check.ValueKind != JsonValueKind.True))
                throw new ArgumentException("Use an array of steps or an object with steps and require_verification=true.");
            var item = new SavedWorkflow(pair.Name, guarded ? value.GetProperty("steps") : value, guarded);
            result.Add(item.Spec.Name, item);
        }
        return result;
    }

    internal static string Identifier(string name)
    {
        if (name.Length is < 1 or > 48 || !char.IsAsciiLetterLower(name[0]) ||
            name.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_'))
            throw new ArgumentException("Use 1 to 48 lowercase letters, digits or underscores, starting with a letter.");
        return name;
    }

    // An omitted input keeps its default. Without a default it is required.
    private static (string Name, JsonElement? Default)? Parameter(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("$input", out var key)) return null;
        bool optional = value.TryGetProperty("default", out var initial);
        if (value.EnumerateObject().Count() != (optional ? 2 : 1) || key.ValueKind != JsonValueKind.String)
            throw new ArgumentException("Use {\"$input\":\"name\"}, with an optional default, in a typed step input.");
        return (Identifier(key.GetString()!), optional ? initial : null);
    }

    internal SavedWorkflow(string name, JsonElement steps, bool guarded = false)
    {
        Identifier(name);
        Steps = steps;
        RequiresVerification = guarded;
        var fields = Workflow.Input.GetProperty("properties");
        ToolSpec.ValidateValue(steps, fields.GetProperty("steps"), name);
        var properties = fields.EnumerateObject().Where(p => BimCatalog.PreviewField(p.Name))
            .ToDictionary(p => p.Name, p => p.Value);
        var required = new HashSet<string> { "document_id" };
        if (guarded) required.Add("verify_snapshot_id");
        var names = new List<string>();
        var shared = new Dictionary<string, (string Schema, string? Default)>();
        foreach (var step in steps.EnumerateArray())
        {
            string operation = step.GetProperty("operation").GetString()!;
            var tool = BimCatalog.StepTool(operation, names.Count + 1);
            names.Add(operation);
            var input = JsonSerializer.SerializeToElement(BimCatalog.StepInput(step.GetProperty("input"), names.Count, null));
            var allowed = tool.Input.GetProperty("properties");
            foreach (var key in tool.Input.GetProperty("required").EnumerateArray())
                if (!key.ValueEquals("document_id") && !input.TryGetProperty(key.GetString()!, out _))
                    throw new ArgumentException($"{name}: missing {operation}.{key}.");
            foreach (var p in input.EnumerateObject())
            {
                if (!allowed.TryGetProperty(p.Name, out var field))
                    throw new ArgumentException($"{name}: invalid step field {operation}.{p.Name}.");
                ToolSpec.ValidateValue(p.Value, field, $"{name}.{operation}.{p.Name}", Declare);
            }
        }

        bool Declare(JsonElement value, JsonElement field)
        {
            if (Parameter(value) is not { } item) return false;
            string key = item.Name;
            if (item.Default is { } initial)
                ToolSpec.ValidateValue(initial, field, $"{name}.{key}.default");

            var use = (Schema: field.GetRawText(), Default: item.Default?.GetRawText());
            if (key == "steps" || BimCatalog.PreviewField(key) ||
                shared.TryGetValue(key, out var previous) && previous != use)
                throw new ArgumentException($"{name}: reserved or incompatible input {key}.");
            if (shared.TryAdd(key, use))
            {
                properties[key] = field;
                if (use.Default == null) required.Add(key);
                else if (use.Default.Length <= 200)
                {
                    var schema = field.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                    schema["default"] = item.Default!.Value;
                    properties[key] = JsonSerializer.SerializeToElement(schema);
                }
            }
            return true;
        }
        // Earlier libraries could name a required input "report". Its value
        // must still go to the step, never to the optional output control.
        reportOption = properties.TryAdd("report", fields.GetProperty("report"));
        var hint = reportOption ? " report=full for full readback." : "";
        if (guarded) hint += " Pass a new verify_snapshot_id from snapshot_model_state with expect.";
        Spec = new ToolSpec("workflow." + name,
            $"Preview {names.Count} saved steps. Use field=steps to inspect them.{hint} Operations: {string.Join(", ", names.Distinct())}.",
            JsonSerializer.Serialize(new { type = "object", properties, required, additionalProperties = false }));
    }

    internal (ToolSpec, JsonElement) Bind(JsonElement args)
    {
        Spec.Validate(args);
        var request = args.EnumerateObject().Where(p => BimCatalog.PreviewField(p.Name) || reportOption && p.Name == "report")
            .ToDictionary(p => p.Name, p => p.Value);
        int budget = Protocol.RequestLimit;
        object BindValue(JsonElement value)
        {
            if (Parameter(value) is not { } parameter)
                return value.ValueKind switch
                {
                    JsonValueKind.Array => value.EnumerateArray().Select(BindValue).ToArray(),
                    JsonValueKind.Object => value.EnumerateObject().ToDictionary(p => p.Name, p => BindValue(p.Value)),
                    _ => value
                };
            var bound = args.TryGetProperty(parameter.Name, out var given) ? given : parameter.Default!.Value;
            budget -= bound.GetRawText().Length;
            if (budget < 0) throw new ArgumentException("Reduce expanded workflow inputs to 512 KiB.");
            return bound;
        }
        request.Add("steps", JsonSerializer.SerializeToElement(Steps.EnumerateArray().Select(step => new
        {
            operation = step.GetProperty("operation"),
            input = step.GetProperty("input").EnumerateObject().ToDictionary(p => p.Name, p => BindValue(p.Value))
        })));
        // The ordinary workflow validator runs after binding, then Revit checks
        // every step again with resolved IDs. No special commit path.
        return (Workflow, JsonSerializer.SerializeToElement(request));
    }
}
