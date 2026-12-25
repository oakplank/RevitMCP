using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace RevitMCP.Addin;

// Modeless. Only detached state and local controls are used here. No Revit
// API calls from the timer or button callbacks.
internal sealed class SessionWindow : Window
{
    private readonly Brush ink, muted, line, accent, caution, surface, rule;
    private readonly SessionActivity activity;
    private readonly Func<bool> paused;
    private readonly Func<string?> trusted;
    private ReceiptHistory? history;
    private readonly TextBlock state, info, privacy, recording, projectName, empty;
    private readonly Button pause, end, keep;
    private long clearedUntil;
    private readonly StackPanel rows = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool forget, showingEnabled;
    private SessionActivity.Row[] previous = [];
    internal Func<string?> Failure { get; init; } = () => null; // Why no new client can connect.
    internal int Limit { get; init; } = int.MaxValue;

    internal SessionWindow(nint owner, bool dark, SessionActivity activity, Func<bool> paused, Action<bool> setPaused,
        Func<string?> trusted, Action revoke, ReceiptHistory? history, string project)
    {
        this.activity = activity;
        this.paused = paused;
        this.trusted = trusted;
        Brush Color(string light, string dim) => (Brush)new BrushConverter().ConvertFromString(dark ? dim : light)!;
        ink = Color("#172C3A", "#F1F5F8");
        muted = Color("#475D6A", "#B8C7D1");
        line = Color("#DFE6EC", "#364653");
        rule = Color("#A8B6C1", "#69818F");
        surface = Color("#F4F7FA", "#2A3742");
        accent = Color("#006F62", "#64D8BE");
        caution = Color("#9D470A", "#FFC086");
        Background = Color("#FFFFFF", "#212931");
        Title = "RevitMCP  |  Session";
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13;
        ShowInTaskbar = false;
        Width = 808;
        Height = 564;
        MinWidth = 704;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        if (owner != 0) _ = new WindowInteropHelper(this) { Owner = owner };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };

        var body = new DockPanel { Margin = new Thickness(24, 18, 24, 20) };
        Content = body;
        void DockItem(UIElement item, Dock side = Dock.Top)
        {
            DockPanel.SetDock(item, side);
            body.Children.Add(item);
        }

        var header = new DockPanel();
        pause = Command("Pause", (_, _) => { setPaused(!paused()); Refresh(); });
        end = Command("End trust", (_, _) => { revoke(); clearedUntil = Environment.TickCount64 + 2500; Refresh(); });
        end.ToolTip = "Discard pending previews on all connections and require review for C#.";
        pause.ToolTip = "Block new Revit work, clear pending requests and end script trust. Work already running is allowed to finish.";
        DockPanel.SetDock(pause, Dock.Right);
        DockPanel.SetDock(end, Dock.Right);
        header.Children.Add(pause);
        header.Children.Add(end);
        state = Label("", ink, 21, true);
        header.Children.Add(state);
        DockItem(header);
        info = Label("", muted);
        info.Margin = new Thickness(0, 5, 0, 19);
        info.TextWrapping = TextWrapping.Wrap; // Never cut off who commits without review.
        DockItem(info);

        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        keep = Command("", HistoryClick);
        DockPanel.SetDock(keep, Dock.Right);
        footer.Children.Add(keep);
        var details = new StackPanel();
        var historyTitle = new DockPanel();
        recording = Label("", ink, 14, true);
        historyTitle.Children.Add(recording);
        projectName = Label("", muted);
        historyTitle.Children.Add(projectName);
        details.Children.Add(historyTitle);
        privacy = Label("", muted);
        privacy.Margin = new Thickness(0, 3, 0, 0);
        privacy.TextWrapping = TextWrapping.Wrap;
        details.Children.Add(privacy);
        footer.Children.Add(details);
        DockItem(footer, Dock.Bottom);
        DockItem(new Border { Height = 1, Background = line }, Dock.Bottom);
        var headings = Line(["Time", "Client", "Operation", "Status", "Queue", "Work", "Review"], null);
        DockItem(headings);
        var list = new ScrollViewer
        {
            Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        rows.SizeChanged += (_, _) => headings.Padding = new Thickness(0, 0, Math.Max(0, list.ActualWidth - rows.ActualWidth), 0);
        body.Children.Add(list);
        empty = Label("", muted);
        empty.Margin = new Thickness(10, 22, 10, 0);

        timer.Tick += (_, _) => Refresh();
        Closed += (_, _) => timer.Stop();
        Loaded += (_, _) => timer.Start();
        Bind(history, project);
        Refresh();
    }

    // The panel belongs to the Revit process, not to a view. Follow the project
    // instead of closing. Never carry a pending removal over to another file.
    internal void Bind(ReceiptHistory? value, string project)
    {
        history = value;
        forget = false;
        projectName.Text = project.Length == 0 ? "" : "   /   " + project;
        ShowHistory();
    }

    private Button Command(string title, RoutedEventHandler handler)
    {
        var button = new Button
        {
            Content = title, Padding = new Thickness(14, 6, 14, 6), MinWidth = 90, MinHeight = 32,
            Background = surface, BorderBrush = rule, Foreground = ink, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
        };
        // The native hover and pressed states use the system palette.
        button.MouseEnter += (_, _) => button.SetResourceReference(ForegroundProperty, SystemColors.ControlTextBrushKey);
        button.MouseLeave += (_, _) => button.Foreground = ink;
        button.Click += handler;
        return button;
    }

    private static TextBlock Label(string text, Brush color, double size = 13, bool strong = false) =>
        new()
        {
            Text = text, Foreground = color, FontSize = size, VerticalAlignment = VerticalAlignment.Center,
            FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis
        };

    private Border Line(string[] values, Brush? status, Border? existing = null)
    {
        // Refresh the text in place. Rebuilding 350 controls and their grids
        // every second steals time from Revit's own UI thread.
        if (existing?.Child is Grid row)
        {
            for (int i = 0; i < values.Length; i++)
            {
                var cell = (TextBlock)row.Children[i];
                if (cell.Text != values[i]) cell.Text = values[i];
                if (i == 2) cell.ToolTip = values[i];
                if (i == 3) cell.Foreground = status;
            }
            return existing;
        }

        var grid = new Grid { Height = 34, Margin = new Thickness(10, 0, 5, 0) };
        int[] widths = [72, 68, 0, 100, 65, 65, 65];
        for (int i = 0; i < values.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = widths[i] == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(widths[i])
            });
            var cell = Label(values[i], i == 3 && status != null ? status : i == 2 && status != null ? ink : muted, status == null ? 12 : 13, status == null);
            cell.Margin = new Thickness(0, 0, 6, 0);
            if (i >= 4) cell.TextAlignment = TextAlignment.Right;
            if (i == 2) cell.ToolTip = values[i];
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
        }
        return new Border { Child = grid, Background = status == null ? surface : null, BorderBrush = line, BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    private static string Time(long ms) => ms < 1000 ? $"{ms} ms" : $"{ms / 1000d:0.0} s";

    private static string Display(string key) =>
        char.ToUpperInvariant(key[0]) + key[1..].Replace('_', ' ').Replace("revit", "Revit")
            .Replace("c#", "C#").Replace("bim", "BIM").Replace(" api", " API").Replace(" dwg", " DWG").Replace(" pdf", " PDF");

    private void Refresh()
    {
        bool stopped = paused();
        string? grant = trusted();
        state.Text = stopped ? "Paused" : Environment.TickCount64 < clearedUntil ? "Previews cleared" : "Session activity";
        state.Foreground = stopped ? caution : ink;
        pause.Content = stopped ? "Resume" : "Pause";
        end.Visibility = stopped ? Visibility.Collapsed : Visibility.Visible;
        string? broken = Failure();
        int connected = activity.Connections;
        bool full = connected >= Limit;
        string automatic = string.Join(", ", activity.Automatic.Select(id => id[..6]));
        info.Foreground = broken != null || full ? caution : muted;
        info.Text = broken != null ? $"New clients cannot connect. {broken} Retrying." :
            $"Revit {Target.Year}   /   PID {Environment.ProcessId}     ·     {connected}{(full ? " of " + Limit : "")} connected     ·     {activity.Queued} queued     ·     " +
            (grant == null ? "C# review required" : "C# trusted for " + grant[..6]) +
            (automatic.Length == 0 ? "" : $"     ·     Automatic commits: {automatic}");
        end.Content = grant == null ? "Clear previews" : "End trust";

        var sample = activity.Rows(50);
        empty.Text = stopped ? "Resume to accept requests." :
            activity.Connections == 0 ? "Waiting for a client. Connect to this Revit process from your MCP client." :
            "Connected. Requests will appear here as they arrive.";
        if (previous.SequenceEqual(sample) && rows.Children.Count != 0) return;
        if (previous.Length == 0) rows.Children.Clear();
        if (rows.Children.Count > sample.Length)
            rows.Children.RemoveRange(sample.Length, rows.Children.Count - sample.Length);
        if (sample.Length == 0) rows.Children.Add(empty);
        for (int i = 0; i < sample.Length; i++)
        {
            var r = sample[i];
            if (i < previous.Length && previous[i] == r) continue;
            var existing = i < rows.Children.Count ? (Border)rows.Children[i] : null;
            var color = r.Outcome is "failed" or "cancelled" or "not_started" or "expired" or "declined" or "unknown" ? caution : r.Outcome == "completed" ? muted : accent;
            var lineItem = Line([r.At.ToLocalTime().ToString("HH:mm:ss"), r.Connection[..6],
                Display(r.Operation), Display(r.Outcome), Time(r.QueueMs), Time(r.WorkMs), r.ReviewMs == 0 ? "—" : Time(r.ReviewMs)], color, existing);
            if (existing == null) rows.Children.Add(lineItem);
        }
        previous = sample;
    }

    private void ShowHistory()
    {
        showingEnabled = history?.Enabled == true;
        keep.Visibility = history == null || !showingEnabled && !history.CanRecord ? Visibility.Collapsed : Visibility.Visible;
        recording.Text = history == null ? "Local history" :
            showingEnabled && history.CanRecord ? "Local history on" : "Local history off";
        recording.Foreground = showingEnabled && history?.CanRecord == true ? accent : ink;
        keep.Content = forget ? "Confirm removal" : showingEnabled ? "Forget history" : "Keep history";
        privacy.Text = history == null ? "Available for saved local projects without worksharing." :
            forget ? "Remove the local history for this file? This leaves the project unchanged." :
            !history.CanRecord ? "Recording stopped. You can remove the existing history on this PC." :
            history.HadError || history.HasGap() ? "History may be incomplete. Check the model before repeating an edit." :
            showingEnabled ? "Connected clients can read the last 50 receipts. This local file is unencrypted." :
            "Keep times, operations, counts and sample IDs on this PC. The file is unencrypted. Connected clients can read it.";
    }

    private void HistoryClick(object sender, RoutedEventArgs args)
    {
        if (history == null) return;
        try
        {
            if (showingEnabled && !forget) forget = true;
            else
            {
                if (forget) history.Forget();
                else history.Enable();
                forget = false;
            }
            ShowHistory();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            forget = false;
            ShowHistory();
            privacy.Text = "Could not update local history. Check access to the RevitMCP folder.";
        }
    }
}
