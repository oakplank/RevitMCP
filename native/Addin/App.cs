using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMCP.Addin;

public sealed class App : IExternalApplication
{
    private PipeServer? server;
    private Dispatcher? handler;
    internal static App? Current { get; private set; }

    public Result OnStartup(UIControlledApplication app)
    {
        try
        {
            var assembly = typeof(App).Assembly.Location;
            var bridge = Path.Combine(Path.GetDirectoryName(assembly)!, "RevitMCP.exe");
            if (!File.Exists(bridge)) throw new FileNotFoundException($"Missing {bridge}. Reinstall RevitMCP.");
            handler = new Dispatcher();
            app.ControlledApplication.DocumentChanged += handler.Changed;
            app.ControlledApplication.DocumentClosing += handler.Closing;
            ModelTools.SweepStaleStaging();
            server = new PipeServer(Protocol.PipeName(Environment.ProcessId), bridge, handler.Dispatch, handler.Disconnect);
            server.Start();
            var panel = app.CreateRibbonPanel("RevitMCP");
            panel.AddItem(new PushButtonData("RevitMCPEndTrust", "End trust", assembly, typeof(EndTrust).FullName)
            {
                ToolTip = "Require review for each C# request again and discard all pending previews."
            });
            Current = this;
            return Result.Succeeded;
        }
        catch (Exception e)
        {
            OnShutdown(app);
            TaskDialog.Show("RevitMCP could not start", e.Message);
            return Result.Failed;
        }
    }

    internal void EndTrust()
    {
        handler!.Revoke();
        string message = server?.Failure is string failure
            ? $"Connection stopped. {failure}"
            : $"Revit process {Environment.ProcessId}. Each code request requires your approval.";
        TaskDialog.Show("RevitMCP", $"Trust and pending previews cleared.\n\n{message}");
    }

    public Result OnShutdown(UIControlledApplication app)
    {
        Current = null;
        server?.Dispose();
        if (handler != null)
        {
            app.ControlledApplication.DocumentChanged -= handler.Changed;
            app.ControlledApplication.DocumentClosing -= handler.Closing;
            handler.Dispose();
            handler = null;
        }
        return Result.Succeeded;
    }
}

[Transaction(TransactionMode.Manual)]
public sealed class EndTrust : IExternalCommand
{
    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        App.Current?.EndTrust();
        return Result.Succeeded;
    }
}
