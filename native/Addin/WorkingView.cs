using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

internal static class WorkingView
{
    // Revit can report an auxiliary browser as ActiveView while the same
    // drawing stays open. Preserve sheets, schedules and other real views.
    internal static View? Current(UIDocument? ui)
    {
        var view = ui?.ActiveView;
        return view?.ViewType is ViewType.ProjectBrowser or ViewType.SystemBrowser
            ? ui!.ActiveGraphicalView
            : view;
    }

    // GetElementIds omits linked selections and cannot identify a picked
    // part. Keep value keys, never a live Revit reference, across reviews.
    internal readonly record struct Pick(long Host, long? Linked, string? Detail);

    internal static Pick[] Selection(UIDocument ui)
    {
        var doc = ui.Document;
        return ui.Selection.GetReferences().Select(r =>
        {
            long? linked = r.LinkedElementId?.Value;
            if (linked < 0) linked = null;
            bool whole = linked == null && r.ElementReferenceType == ElementReferenceType.REFERENCE_TYPE_NONE;
            return new Pick(r.ElementId.Value, linked, whole ? null : r.ConvertToStableRepresentation(doc));
        }).OrderBy(p => p.Host).ThenBy(p => p.Detail, StringComparer.Ordinal).ToArray();
    }

    // A deletion can remove the selected element before the group closes.
    internal static bool SameSelection(UIDocument ui, Pick[] before, long[]? deleted = null)
    {
        var current = Selection(ui);
        if (deleted is not { Length: > 0 }) return before.SequenceEqual(current);
        var removed = deleted.ToHashSet();
        return before.Where(p => !removed.Contains(p.Host)).SequenceEqual(current.Where(p => !removed.Contains(p.Host)));
    }

    // Revit can clear the selection when a temporary group rolls back.
    internal static void RestoreSelection(UIDocument ui, Pick[] before)
    {
        var doc = ui.Document;
        if (!doc.IsValidObject || SameSelection(ui, before)) return;
        if (before.All(p => p.Detail == null))
            ui.Selection.SetElementIds(before.Select(p => new ElementId(p.Host)).ToArray());
        else
            ui.Selection.SetReferences(before.Select(p => p.Detail is { } detail
                ? Reference.ParseFromStableRepresentation(doc, detail)
                : new Reference(doc.GetElement(new ElementId(p.Host)))).ToArray());
    }

    internal static View Require(UIDocument ui) => Current(ui)
        ?? throw new InvalidOperationException("Activate a drawing view in the open document.");
}
