using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace RevitMCP.Addin;

public sealed class App : IExternalApplication
{
    private PipeServer? server;
    private Dispatcher? handler;
    private SessionWindow? session;
    private Document? shown;
    private int? closing;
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
            app.ControlledApplication.DocumentClosed += handler.Closed;
            app.ControlledApplication.DocumentSavedAs += ReceiptHistory.SavedAs;
            app.ControlledApplication.DocumentSaved += ReceiptHistory.Saved;
            ModelTools.SweepStaleStaging();
            server = new PipeServer(Protocol.PipeName(Environment.ProcessId), bridge, handler.Dispatch, handler.Disconnect, handler.Activity.Connected);
            server.Start();
            var panel = app.CreateRibbonPanel("RevitMCP");
            panel.AddItem(new PushButtonData("RevitMCPSession", "Session", assembly, typeof(ShowSession).FullName)
            {
                ToolTip = "Inspect connected clients, timings and local history. Pause or resume RevitMCP.",
                AvailabilityClassName = typeof(AlwaysAvailable).FullName
            });
            panel.AddItem(new PushButtonData("RevitMCPEndTrust", "End trust", assembly, typeof(EndTrust).FullName)
            {
                ToolTip = "Require review for each C# request again and discard all pending previews.",
                AvailabilityClassName = typeof(AlwaysAvailable).FullName
            });
            app.ControlledApplication.DocumentClosing += Closing;
            app.ControlledApplication.DocumentClosed += Closed;
            app.ControlledApplication.DocumentSavedAs += SavedAs;
            app.ViewActivated += Activated;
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

    // View changes, staged family files and other documents are routine during
    // agent work. Only the local history section depends on the project.
    private bool Showing(Document? doc) => shown is { IsValidObject: true } && shown.Equals(doc);
    private void Closing(object? sender, DocumentClosingEventArgs e) { if (Showing(e.Document)) closing = e.DocumentId; }
    private void Closed(object? sender, DocumentClosedEventArgs e)
    {
        if (closing != e.DocumentId) return;
        closing = null;
        if (e.Status == RevitAPIEventStatus.Succeeded) Bind(null); // Not when the save prompt was cancelled.
    }
    private void SavedAs(object? sender, DocumentSavedAsEventArgs e)
    {
        if (e.Status != RevitAPIEventStatus.Succeeded || e.Document is not { IsValidObject: true } doc) return;
        handler?.SavedAs(doc);
        if (Showing(doc)) Bind(doc);
    }
    private void Activated(object? sender, ViewActivatedEventArgs e)
    {
        if (session != null && e.Document is { IsValidObject: true } doc && !Showing(doc)) Bind(doc);
    }
    private void Bind(Document? doc)
    {
        shown = doc;
        closing = null;
        session?.Bind(ReceiptHistory.ForSession(doc), doc?.Title ?? "");
    }

    internal void Pause() => handler?.SetPaused(true);

    internal void Show(UIApplication ui)
    {
        var doc = ui.ActiveUIDocument?.Document;
        if (session != null)
        {
            if (!Showing(doc)) Bind(doc);
            if (session.WindowState == System.Windows.WindowState.Minimized) session.WindowState = System.Windows.WindowState.Normal;
            session.Activate();
            return;
        }
        var service = handler!;
        shown = doc;
        session = new SessionWindow(ui.MainWindowHandle, UIThemeManager.CurrentTheme == UITheme.Dark,
            service.Activity, () => service.Paused, service.SetPaused, () => service.TrustedSession, service.Revoke,
            ReceiptHistory.ForSession(doc), doc?.Title ?? "") { Failure = () => server?.Failure, Limit = PipeServer.Limit };
        session.Closed += (_, _) => { session = null; shown = null; closing = null; };
        session.Show();
    }

    internal void EndTrust()
    {
        handler!.Revoke();
        string message = server?.Failure is string failure
            ? $"Connection stopped. {failure}"
            : $"Revit process {Environment.ProcessId}. Each C# request requires your approval. " +
                "Automatic BIM commits remain enabled on connections configured for them. To stop new requests, open Session and choose Pause.";
        TaskDialog.Show("RevitMCP", $"Trust and pending previews cleared.\n\n{message}");
    }

    public Result OnShutdown(UIControlledApplication app)
    {
        Current = null;
        app.ControlledApplication.DocumentClosing -= Closing;
        app.ControlledApplication.DocumentClosed -= Closed;
        app.ControlledApplication.DocumentSavedAs -= SavedAs;
        app.ViewActivated -= Activated;
        session?.Close();
        server?.Dispose();
        if (handler != null)
        {
            app.ControlledApplication.DocumentChanged -= handler.Changed;
            app.ControlledApplication.DocumentClosing -= handler.Closing;
            app.ControlledApplication.DocumentClosed -= handler.Closed;
            app.ControlledApplication.DocumentSavedAs -= ReceiptHistory.SavedAs;
            app.ControlledApplication.DocumentSaved -= ReceiptHistory.Saved;
            handler.Dispose();
            handler = null;
        }
        return Result.Succeeded;
    }
}

// Pause belongs to the process. It must be possible to resume with no project open.
public sealed class AlwaysAvailable : IExternalCommandAvailability
{
    public bool IsCommandAvailable(UIApplication app, CategorySet selected) => true;
}

[Transaction(TransactionMode.Manual)]
public sealed class ShowSession : IExternalCommand
{
    public Result Execute(ExternalCommandData data, ref string message, ElementSet elements)
    {
        App.Current?.Show(data.Application);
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
