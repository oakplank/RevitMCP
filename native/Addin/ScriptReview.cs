using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace RevitMCP.Addin;

// The person said no or did not answer. The operation never started.
internal sealed class ReviewEnded(string reason, string message) : OperationCanceledException(message)
{
    internal string Reason => reason;
}

internal static class ScriptReview
{
    // No action is the default. Closing the window or pressing Escape denies the request.
    internal static bool Ask(nint owner, string document, string view, string details, string? previewSummary,
        string images, CancellationToken cancellation, bool house = false, EditReview? edit = null, long expiresAt = long.MaxValue)
    {
        bool bim = edit != null;
        bool commit = previewSummary != null;
        var content = new DockPanel { Margin = new Thickness(20) };
        var window = new Window
        {
            Title = bim ? "RevitMCP  |  Review model edit" : house ? "RevitMCP  |  Review house plan" : "RevitMCP  |  Review C#",
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(860, SystemParameters.WorkArea.Width),
            Height = Math.Min(690, SystemParameters.WorkArea.Height),
            MinWidth = Math.Min(640, SystemParameters.WorkArea.Width), MinHeight = Math.Min(560, SystemParameters.WorkArea.Height), FontSize = 14,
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
            Text = edit != null ? edit.Title : house ? "Build this house in Revit?" :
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
            "compare" => "Before and after images",
            "detail" => "Annotation close-up",
            _ => "No images"
        };
        string file = System.IO.Path.GetFileName(document);
        string display = file.Length == 0 || file == document ? document : file + "    ·    " + document;
        Add(new TextBlock
        {
            Text = $"{display}\n" + (bim ? "" : $"{capture}     •     ") + $"Current view  {view}" +
                (SessionActivity.Reviewer is string client ? $"     •     Client {client[..6]}" : ""),
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = $"{document}\n{view}",
            Margin = new Thickness(0, 6, 0, 8)
        }, Dock.Top);
        void Notice(string text, Brush color, int height) =>
            Add(new ScrollViewer
            {
                MaxHeight = height, Margin = new Thickness(0, 0, 0, 8), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Foreground = color }
            }, Dock.Top);
        if (edit != null && edit.Context() is { Length: > 0 } context) Notice(context, SystemColors.WindowTextBrush, 46);
        if (commit)
            Add(new TextBlock
            {
                Text = $"Preview showed {previewSummary}." +
                    (house || bim ? "" : " Running the same code again can give different results."),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
            }, Dock.Top);
        if (edit != null && edit.Attention() is { Length: > 0 } flags)
            Notice(flags, SystemParameters.HighContrast ? SystemColors.WindowTextBrush : Brushes.DarkRed, 78);
        Add(new TextBlock
        {
            Text = bim ? "Apply runs this request again. Undo covers the model edit. Results and images go to the MCP client." :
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
        // Other clients can have reviews waiting behind this one. The Session window
        // cannot take a click while a review is open, so offer the stop here.
        var stop = new Button { Content = "Cancel and pause", Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(14, 6, 14, 6),
            ToolTip = "Decline this request, clear all waiting requests and previews, and pause RevitMCP. Resume from Session." };
        actions.Children.Add(stop);
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(20, 6, 20, 6) };
        var run = new Button
        {
            Content = bim ? "Apply change" : house ? "Build house" : commit ? "Commit once" : "Preview once",
            Margin = new Thickness(10, 0, 0, 0), Padding = new Thickness(20, 6, 20, 6)
        };
        actions.Children.Add(cancel);
        actions.Children.Add(run);
        var countdown = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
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
        content.Children.Add(edit?.Body() ?? new TextBox
        {
            Text = details, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), Padding = new Thickness(8),
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        trust.Click += (_, _) => run.Content = trust.IsChecked == true
            ? (commit ? "Trust and commit" : "Trust and preview")
            : (commit ? "Commit once" : "Preview once");
        run.Click += (_, _) => window.DialogResult = true;
        bool halt = false;
        stop.Click += (_, _) => { halt = true; window.Close(); };
        window.Loaded += (_, _) => cancel.Focus();
        // The next review can open in the same place within milliseconds. The second
        // half of a double-click must not approve a request nobody has read.
        run.IsEnabled = false;
        long readable = Environment.TickCount64 + 1000;

        long deadline = Math.Min(expiresAt, Environment.TickCount64 + 120_000);
        void Remaining(long ms)
        {
            long seconds = (Math.Max(0, ms) + 999) / 1000;
            countdown.Text = $"Review expires in {seconds / 60}:{seconds % 60:00}";
        }
        Remaining(deadline - Environment.TickCount64);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            long remaining = deadline - Environment.TickCount64;
            if (cancellation.IsCancellationRequested || remaining <= 0) { window.Close(); return; }
            Remaining(remaining);
            if (!run.IsEnabled && Environment.TickCount64 >= readable) run.IsEnabled = true;
        };
        timer.Start();
        bool? approved;
        SessionActivity.Reviewing(true);
        try { approved = window.ShowDialog(); }
        finally { SessionActivity.Reviewing(false); timer.Stop(); }
        if (halt)
        {
            App.Current?.Pause();
            throw new ReviewEnded("declined", "The user cancelled this review and paused RevitMCP. Nothing ran. Do not retry.");
        }
        if (cancellation.IsCancellationRequested)
            throw new ReviewEnded("cancelled", "Cancelled while waiting for review. Nothing ran.");
        if (Environment.TickCount64 >= deadline)
            throw new ReviewEnded("review_expired", "Review expired. Nothing ran. Do not retry.");
        if (approved != true)
            throw new ReviewEnded("declined", "Review cancelled. Nothing ran. Do not retry.");
        return !house && !bim && trust.IsChecked == true;
    }
}
