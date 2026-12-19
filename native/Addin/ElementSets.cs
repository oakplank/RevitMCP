using System.Security.Cryptography;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

// A session is owned by one pipe and one open document. Retain identities,
// never live element wrappers or the results of parameter reads.
internal sealed partial class BimSession(Document document) : IDisposable
{
    internal Document Document { get; } = document;
    private sealed record Set(string Handle, string Source, (long Id, string UniqueId)[] Members);
    private readonly Queue<Set> sets = new();
    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    internal string Store(IReadOnlyList<ElementId> ids, string source, CancellationToken token)
    {
        if (ids.Count > 50_000) throw new ArgumentException("Narrow the filter to at most 50,000 elements before storing.");
        var members = ids.Select(id =>
        {
            token.ThrowIfCancellationRequested();
            var e = Document.GetElement(id) ?? throw new ArgumentException($"Missing element {id.Value}.");
            return (id.Value, e.UniqueId);
        }).ToArray();
        while (sets.Count >= 12 || sets.Sum(s => s.Members.Length) + members.Length > 100_000) sets.Dequeue();
        var item = new Set(NewToken(), source, members);
        sets.Enqueue(item);
        return item.Handle;
    }

    internal object List() => new
    {
        status = "success",
        sets = sets.Select(s => new { result_handle = s.Handle, count = s.Members.Length, source = s.Source })
    };

    internal ElementId[] Resolve(UIDocument ui, JsonElement args, CancellationToken token, int limit = 50_000)
    {
        ElementId[] ids;
        if (args.TryGetProperty("result_handle", out var key))
        {
            var stored = sets.FirstOrDefault(s => key.ValueEquals(s.Handle))
                ?? throw new ArgumentException("Unknown or expired result_handle. Run the filter again on this connection.");
            if (stored.Members.Length > limit) throw new ArgumentException($"Narrow the set to {limit} elements or fewer.");
            ids = stored.Members.Select(member =>
            {
                token.ThrowIfCancellationRequested();
                var id = new ElementId(member.Id);
                if (Document.GetElement(id)?.UniqueId != member.UniqueId)
                    throw new InvalidOperationException($"Stored element {member.Id} is missing or replaced. Refresh the entire set.");
                return id;
            }).ToArray();
        }
        else if (args.TryGetProperty("use_active_selection", out var use) && use.GetBoolean())
            ids = ui.Selection.GetElementIds().OrderBy(id => id.Value).ToArray();
        else ids = ModelTools.Ids(args, "element_ids").Select(i => new ElementId(i)).ToArray();
        if (ids.Length > limit) throw new ArgumentException($"Use at most {limit} elements.");
        if (ids.Distinct().Count() != ids.Length) throw new ArgumentException("Duplicate element ID.");
        return ids;
    }
}

internal static partial class ModelTools
{
    private static bool Flag(JsonElement args, string key, bool fallback = false) =>
        args.TryGetProperty(key, out var value) ? value.GetBoolean() : fallback;

    private static Dictionary<string, object?> SetPage(BimSession session, IReadOnlyList<ElementId> ids, JsonElement args,
        string source, CancellationToken token, bool store = false)
    {
        var result = Elements(session.Document, ids, args);
        if (store || Flag(args, "store")) result["result_handle"] = session.Store(ids, source, token);
        return result;
    }

    private static object ActiveElements(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var view = ResolveView(ui, args);
        if (!FilteredElementCollector.IsViewValidForElementIteration(session.Document, view.Id))
            throw new ArgumentException($"Cannot collect elements in {view.Name}.");
        using var collector = new FilteredElementCollector(session.Document, view.Id);
        var categories = Names(args, "category_names").Select(n => CategoryId(session.Document, n)).ToArray();
        if (categories.Length > 0) collector.WherePasses(new ElementMulticategoryFilter(categories));
        var ids = collector.WhereElementIsNotElementType().ToElementIds().OrderBy(id => id.Value).ToArray();
        return SetPage(session, ids, args, $"view {view.Id.Value}", token);
    }

    private static object Refine(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var op = Text(args, "operator") ?? "equals";
        var values = args.TryGetProperty("values", out var input) ? input.EnumerateArray().Select(v => v.GetString()!).ToArray() : [];
        if ((op is "blank" or "missing" or "populated" or "ambiguous") != (values.Length == 0))
            throw new ArgumentException("Provide values for text comparisons only. Use blank, missing, ambiguous or populated without values.");
        var name = Text(args, "parameter_name")!;
        if (name.Length == 0) throw new ArgumentException("Provide a nonblank parameter_name.");
        var classify = Classifier(session.Document, "parameter", name);
        var comparison = Flag(args, "case_sensitive") ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool Matches(ElementId id)
        {
            token.ThrowIfCancellationRequested();
            var key = classify(session.Document.GetElement(id));
            if (op is "blank" or "missing" or "ambiguous") return op == key.State;
            if (key.State != "value" || key.Value == null) return false;
            return op switch
            {
                "populated" => true,
                "contains" => values.Any(v => key.Value.Contains(v, comparison)),
                "starts_with" => values.Any(v => key.Value.StartsWith(v, comparison)),
                "ends_with" => values.Any(v => key.Value.EndsWith(v, comparison)),
                "not_equals" => values.All(v => !key.Value.Equals(v, comparison)),
                _ => values.Any(v => key.Value.Equals(v, comparison))
            };
        }
        var ids = session.Resolve(ui, args, token).Where(Matches).ToArray();
        return SetPage(session, ids, args, $"{name} {op}", token, true);
    }
}
