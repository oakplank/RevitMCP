using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static partial class ModelTools
{
    private static BimResult ApplySteps(UIDocument ui, BimSession session, JsonElement args, CancellationToken token)
    {
        var graphics = new WorkflowGraphics();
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
                var result = Apply(ui, session, request, token, null, graphics);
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
        // Revit evaluates warnings after all steps. Identify related targets,
        // without guessing that the last step caused the failure.
        string RelatedSteps(long id)
        {
            var related = Enumerable.Range(0, results.Count)
                .Where(i => ids[i].Contains(id) || results[i].Outcome.Focus?.Contains(id) == true)
                .Take(3).Select(i => $"step {i + 1} ({results[i].Name})").ToArray();
            return related.Length == 0 ? "" : " in " + string.Join(", ", related);
        }
        var readbacks = new List<object>();
        object Read()
        {
            var rows = new List<object>();
            foreach (var (name, result) in results)
            {
                token.ThrowIfCancellationRequested();
                int index = rows.Count;
                try
                {
                    var measured = result.Read();
                    readbacks.Add(measured);
                    rows.Add(new { step = index + 1, operation = name, result_id = ids[index].Length == 1 ? (long?)ids[index][0] : null,
                        result_ids = ids[index].Length > 1 ? ids[index] : null, result = measured });
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    var targets = (result.Focus ?? []).Concat(ids[index]).ToHashSet();
                    var later = Enumerable.Range(index + 1, results.Count - index - 1)
                        .Where(i => ids[i].Any(targets.Contains) || results[i].Outcome.Focus?.Any(targets.Contains) == true)
                        .Take(3).Select(i => $"step {i + 1} ({results[i].Name})").ToArray();
                    string hint = later.Length == 0 ? "" : " A later step also targets these elements. Check " + string.Join(", ", later) +
                        (name == "update_element_parameters" ? ". Combine exceptions in one updates list." : ". Combine overlapping changes.");
                    throw new InvalidOperationException($"Step {index + 1} ({name}) final check: {ex.Message}{hint}", ex);
                }
            }
            return new { steps = rows, target_view_id = viewId?.Value };
        }
        string? CheckScope()
        {
            for (int i = 0; i < results.Count; i++)
                if (results[i].Outcome.CheckScope?.Invoke() is string issue)
                    return $"Step {i + 1} ({results[i].Name}): {issue}";
            return null;
        }
        object Review(ReviewRows budget) => new
        {
            steps = results.Select((step, i) => new
            {
                step = i + 1, operation = step.Name,
                target_view = step.Outcome.ViewId is { } id && session.Document.GetElement(id) is View view
                    ? $"{view.Name} ({id.Value})" : null,
                result = step.Outcome.Review?.Invoke(budget) ?? readbacks[i]
            }).ToArray(),
            target_view_id = viewId?.Value
        };
        var arrange = results.SelectMany(p => p.Outcome.Arrange ?? []).ToArray();
        bool detail = args.TryGetProperty("capture", out var mode) && mode.ValueEquals("detail");
        if (detail && arrange.Any(t => t.View.Id != viewId))
            throw new ArgumentException("For capture=detail keep the view of the arranged tags as the final target.");
        var annotations = detail
            ? results.Where(p => BimCatalog.AnnotationDetail(p.Name) && p.Outcome.ViewId == viewId)
                .SelectMany(p => p.Outcome.ResultIds ?? []).Distinct().ToArray()
            : null;
        return new(Read, results.SelectMany(p => p.Outcome.Focus ?? []).Distinct().Take(500).ToArray(), viewId,
            ResultIds: annotations, ForceChanged: results.Any(p => p.Outcome.ForceChanged),
            Review: Review, Unrecorded: results.Any(p => p.Outcome.Unrecorded),
            Arrange: arrange, RelatedSteps: RelatedSteps, CheckScope: CheckScope,
            RelativeChanges: results.SelectMany(p => p.Outcome.RelativeChanges ?? []).Distinct().ToArray());
    }
}
