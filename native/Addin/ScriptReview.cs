using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace RevitMCP.Addin;

internal static class ScriptReview
{
    // No action is the default. Closing the window or pressing Escape denies the request.
    internal static bool Ask(nint owner, string document, string view, string details, string? previewSummary,
        string images, CancellationToken cancellation, bool house = false, bool bim = false)
    {
        bool commit = previewSummary != null;
        var content = new DockPanel { Margin = new Thickness(20) };
        var window = new Window
        {
            Title = bim ? "RevitMCP  |  Review model edit" : house ? "RevitMCP  |  Review house plan" : "RevitMCP  |  Review C#",
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(860, SystemParameters.WorkArea.Width),
            Height = Math.Min(690, SystemParameters.WorkArea.Height),
            MinWidth = 580, MinHeight = 500, FontSize = 14,
            ShowInTaskbar = false, Content = content
        };
        _ = new WindowInteropHelper(window) { Owner = owner };

        void Add(UIElement element, Dock dock)
        {
            DockPanel.SetDock(element, dock);
            content.Children.Add(element);
        }

        Add(new TextBlock
        {
            Text = bim ? "Apply this change to the open model?" : house ? "Build this house in Revit?" :
                commit ? "Run again and keep the changes?" : "Preview this code without keeping its edits?",
            FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
        }, Dock.Top);
        string capture = images switch
        {
            "review" => "Plan, 3D and cutaway views",
            "both" => "Active and 3D views",
            "3d" => "3D view",
            "active" => "Active view",
            "target" => "Target view",
            _ => "No images"
        };
        Add(new TextBlock
        {
            Text = $"{document}\n{capture}     •     Current view  {view}",
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = $"{document}\n{view}",
            Margin = new Thickness(0, 6, 0, 8)
        }, Dock.Top);
        if (commit)
            Add(new TextBlock
            {
                Text = $"Preview showed {previewSummary}." +
                    (house || bim ? "" : " Running the same code again can give different results."),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
            }, Dock.Top);
        Add(new TextBlock
        {
            Text = bim ? "Check the operation, target IDs and changes below. This edit will appear as one Undo step. " +
                "Only the fixed operation shown will run. Results and images go to the MCP client." :
                house ? "Check the dimensions and openings against the source plan. The edits will appear as one Undo step. " +
                   "Results and images go to the MCP client." :
                   (commit ? "" : "No preview edits will remain visible in the project. ") +
                   "Code runs with your Windows permissions and can block Revit. Rollback covers only the Revit transaction. " +
                   "File and network actions can persist. Results and images go to the MCP client.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        }, Dock.Top);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, house || bim ? 12 : 0, 0, 0)
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(20, 6, 20, 6) };
        var run = new Button
        {
            Content = bim ? "Apply change" : house ? "Build house" : commit ? "Commit once" : "Preview once",
            Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(20, 6, 20, 6)
        };
        actions.Children.Add(cancel);
        actions.Children.Add(run);
        var countdown = new TextBlock { Text = "Review expires in 2:00", VerticalAlignment = VerticalAlignment.Center };
        var footer = new DockPanel();
        DockPanel.SetDock(actions, Dock.Right);
        footer.Children.Add(actions);
        footer.Children.Add(countdown);
        Add(footer, Dock.Bottom);
        var trust = new CheckBox
        {
            Margin = new Thickness(0, 14, 0, 14),
            Content = new TextBlock
            {
                Text = "Trust this connection for 30 minutes in this document.\n" +
                       "Skip C# reviews, including commits. To stop, use Add-Ins > RevitMCP > End trust.",
                TextWrapping = TextWrapping.Wrap
            }
        };
        if (!house && !bim) Add(trust, Dock.Bottom);
        content.Children.Add(new TextBox
        {
            Text = details, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), Padding = new Thickness(8),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        trust.Click += (_, _) => run.Content = trust.IsChecked == true
            ? (commit ? "Trust and commit" : "Trust and preview")
            : (commit ? "Commit once" : "Preview once");
        run.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => cancel.Focus();

        long deadline = Environment.TickCount64 + 120_000;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            long remaining = deadline - Environment.TickCount64;
            if (cancellation.IsCancellationRequested || remaining <= 0) { window.Close(); return; }
            long seconds = (remaining + 999) / 1000;
            countdown.Text = $"Review expires in {seconds / 60}:{seconds % 60:00}";
        };
        timer.Start();
        bool? approved;
        try { approved = window.ShowDialog(); }
        finally { timer.Stop(); }
        cancellation.ThrowIfCancellationRequested();
        if (Environment.TickCount64 >= deadline)
            throw new OperationCanceledException("Review expired after two minutes. Nothing ran. Do not retry.");
        if (approved != true)
            throw new OperationCanceledException("Review cancelled. Nothing ran. Do not retry.");
        return !house && !bim && trust.IsChecked == true;
    }
}
