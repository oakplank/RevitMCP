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

    internal static View Require(UIDocument ui) => Current(ui)
        ?? throw new InvalidOperationException("Activate a drawing view in the open document.");
}
