using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static BimResult ApplySteps(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var results = new List<(string Name, BimResult Outcome)>();
        var ids = new List<long[]>();
        ElementId? viewId = null;
        string documentId = args.GetProperty("document_id").GetString()!;
        foreach (var step in args.GetProperty("steps").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            int number = results.Count + 1;
            var request = BimCatalog.Step(step, documentId, number, ids);
            try
            {
                var result = Apply(ui, session, request, token);
                if (result.AllowedDeletes != null || result.CheckDeleted != null)
                    throw new ArgumentException("Operations with dependent deletion checks must run separately.");
                viewId = result.ViewId ?? viewId;
                results.Add((request.Name, result));
                ids.Add(result.ResultIds?.Select(i => i.Value).ToArray() ?? []);
                // Newly created views and hosts must be available before the next step.
                if (number < args.GetProperty("steps").GetArrayLength()) session.Document.Regenerate();
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                throw new InvalidOperationException($"Step {number} ({request.Name}): {ex.Message}", ex);
            }
        }
        object Read()
        {
            var rows = new List<object>();
            foreach (var (name, result) in results)
            {
                token.ThrowIfCancellationRequested();
                int index = rows.Count;
                try
                {
                    rows.Add(new { step = index + 1, operation = name, result_id = ids[index].Length == 1 ? (long?)ids[index][0] : null,
                        result_ids = ids[index].Length > 1 ? ids[index] : null, result = result.Read() });
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    throw new InvalidOperationException($"Step {index + 1} ({name}) final check: {ex.Message}", ex);
                }
            }
            return new { steps = rows, target_view_id = viewId?.Value };
        }
        return new(Read, results.SelectMany(p => p.Outcome.Focus ?? []).Distinct().Take(500).ToArray(), viewId,
            ForceChanged: results.Any(p => p.Outcome.ForceChanged));
    }
}
