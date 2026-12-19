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

    // Rolling back a group can clear Revit's selected elements, even for a
    // read-only image export. Restore only the original document's selection.
    internal static void RestoreSelection(UIDocument ui, long[] ids)
    {
        if (ids.Length != 0 && ui.Document.IsValidObject)
            ui.Selection.SetElementIds(ids.Select(id => new ElementId(id)).ToArray());
    }

    internal static View Require(UIDocument ui) => Current(ui)
        ?? throw new InvalidOperationException("Activate a drawing view in the open document.");
}
