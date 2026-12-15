namespace RevitMCP.Setup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                ApplicationConfiguration.Initialize();
                Application.Run(new SetupForm(new Installation()));
                return 0;
            }
            if (args is ["--check"])
            {
                var installed = new Installation();
                installed.CheckInstallation();
                Console.WriteLine(ConnectionCheck.RunAsync(installed.Command, AccessMode.ReadOnly, true, false, CancellationToken.None)
                    .GetAwaiter().GetResult());
                return 0;
            }
            if (args is not (["--install" or "--uninstall" or "--verify"] or
                             ["--install" or "--uninstall" or "--verify", "--root", _]))
            {
                Console.Error.WriteLine($"Usage: {Path.GetFileName(Environment.ProcessPath)} " +
                    "(--install | --uninstall | --verify) [--root <absolute path>] or --check");
                return 2;
            }
            var target = new Installation(args.Length == 3 ? args[2] : null);
            if (args[0] == "--verify")
            {
                target.CheckInstallation();
                Console.WriteLine($"RevitMCP for {Installation.Product} matches this installer.");
                return 0;
            }
            bool install = args[0] == "--install";
            if (install && target.CompatibilityWarning != null) Console.Error.WriteLine(target.CompatibilityWarning);
            target.Apply(install);
            if (install) Console.WriteLine(target.Config());
            return 0;
        }
        catch (Exception error)
        {
            if (args.Length > 0) Console.Error.WriteLine(error.Message);
            else MessageBox.Show(error.Message, "RevitMCP Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }
}

internal sealed class SetupForm : Form
{
    private readonly Installation target;
    private readonly Label status = new();
    private readonly Button install = new();
    private readonly Button uninstall = new() { Text = "Uninstall" };
    private readonly Button copyJson = new() { Text = "Copy MCP JSON" };
    private readonly Button copyCodex = new() { Text = "Copy Codex command" };
    private readonly Button check = new() { Text = "Check connection" };
    private readonly Button preview = new() { Text = "Test C# preview" };
    private readonly CancellationTokenSource closing = new();
    private readonly ComboBox access = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label accessHint = new();
    private AccessMode SelectedAccess => access.SelectedIndex switch
    {
        1 => AccessMode.Model,
        2 => AccessMode.Code,
        _ => AccessMode.ReadOnly
    };
    private readonly CheckBox compact = new() { Text = "Load BIM tools by topic", Checked = true };

    public SetupForm(Installation target)
    {
        this.target = target;
        Text = $"RevitMCP Setup  {typeof(SetupForm).Assembly.GetName().Version!.ToString(3)}";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(574, 536);
        BackColor = SystemColors.Window;

        void Place(Control control, int x, int y, int width, int height)
        {
            control.SetBounds(x, y, width, height);
            if (control is Button button) button.UseVisualStyleBackColor = true;
            Controls.Add(control);
        }

        Place(new Label { Text = $"RevitMCP for {Installation.Product}", Font = new Font(Font.FontFamily, 16) }, 22, 20, 525, 40);
        Place(status, 24, 66, 525, 42);
        Place(install, 24, 114, 158, 34);
        Place(uninstall, 192, 114, 110, 34);
        Place(new Label { Text = "Connect your MCP client", Font = new Font(Font, FontStyle.Bold) }, 24, 174, 504, 22);
        Place(new TextBox { Text = target.Command, ReadOnly = true }, 24, 199, 526, 25);
        Place(new Label { Text = "Choose access for this client. Copy the JSON or run the Codex command in PowerShell." },
            24, 235, 526, 35);
        access.Items.AddRange(["Inspect only", "Model with review", "Model and run C#"]);
        access.SelectedIndex = 1;
        Place(access, 24, 270, 272, 28);
        Place(compact, 314, 268, 236, 28);
        Place(accessHint, 24, 306, 526, 42);
        Place(copyJson, 24, 354, 158, 34);
        Place(copyCodex, 192, 354, 178, 34);
        Place(new Label { Text = "Verify in Revit", Font = new Font(Font, FontStyle.Bold) }, 24, 411, 504, 22);
        Place(new Label { Text = "Check the connection or test C# in a new, unsaved project." },
            24, 436, 526, 24);
        Place(check, 24, 471, 158, 34);
        Place(preview, 192, 471, 178, 34);
        var close = new Button { Text = "Close", DialogResult = DialogResult.Cancel };
        Place(close, 450, 471, 100, 34);
        CancelButton = close;
        FormClosed += (_, _) => closing.Cancel();
        check.Click += async (_, _) => await CheckAsync(false);
        preview.Click += async (_, _) => await CheckAsync(true);
        access.SelectedIndexChanged += (_, _) => RefreshAccess();
        install.Click += (_, _) => Apply(true);
        uninstall.Click += (_, _) =>
        {
            if (MessageBox.Show(this, $"Remove RevitMCP for Revit {Target.Year}? Your MCP client settings will stay in place.",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                Apply(false);
        };
        copyJson.Click += (_, _) => Copy(target.Config(SelectedAccess, compact.Checked), "MCP JSON copied.");
        copyCodex.Click += (_, _) => Copy(
            $"codex mcp add {Target.ServerName} -- '{target.Command.Replace("'", "''")}' " +
            string.Join(" ", Target.LaunchArgs(SelectedAccess, compact.Checked)), "Codex command copied.");
        RefreshState();
        if (target.Installed) VerifyForClient();
    }

    // A receipt can belong to an older release that cannot parse these flags.
    // Never offer a connection to an unverified or outdated executable.
    private bool VerifyForClient()
    {
        try { target.CheckInstallation(); return true; }
        catch (Exception)
        {
            copyJson.Enabled = copyCodex.Enabled = check.Enabled = preview.Enabled = false;
            status.Text = "This installation differs from Setup. Close Revit and your MCP client, then choose Update or repair before connecting.";
            return false;
        }
    }

    private void RefreshAccess()
    {
        preview.Enabled = check.Enabled && SelectedAccess == AccessMode.Code;
        accessHint.Text = SelectedAccess switch
        {
            AccessMode.ReadOnly => "Read model data and check plans. House building and C# are disabled.",
            AccessMode.Model => "Read data and preview houses. Review each build in Revit. C# is disabled.",
            _ => "C# runs with your Windows permissions. Review each script in Revit. A preview cannot undo file or network changes."
        };
    }

    private void RefreshState(bool busy = false)
    {
        bool installed = target.Installed;
        install.Text = installed ? "Update or repair" : "Install";
        install.Enabled = !busy;
        access.Enabled = compact.Enabled = !busy;
        uninstall.Enabled = copyJson.Enabled = copyCodex.Enabled = check.Enabled = installed && !busy;
        RefreshAccess();
        status.Text = installed
            ? $"Installed for this Windows account. Open a project in Revit {Target.Year} and allow RevitMCP to load. Restart Revit after an update."
            : target.CompatibilityWarning ?? "Install for this Windows account. Your existing MCP client settings stay in place.";
        AcceptButton = installed ? CancelButton : install;
    }

    private async Task CheckAsync(bool runPreview)
    {
        var mode = SelectedAccess;
        bool grouped = compact.Checked;
        if (runPreview && mode != AccessMode.Code) return;
        RefreshState(busy: true);
        status.Text = runPreview
            ? "Review the 18 ft test level in Revit. Choose Preview once within two minutes. Leave trust unchecked."
            : "Checking installed files and connecting to Revit…";
        string result;
        try
        {
            await Task.Run(target.CheckInstallation, closing.Token);
            closing.Token.ThrowIfCancellationRequested();
            result = await ConnectionCheck.RunAsync(target.Command, mode, grouped, runPreview, closing.Token);
        }
        catch (Exception error)
        {
            if (closing.IsCancellationRequested) return;
            result = "Check incomplete. " + error.Message;
            MessageBox.Show(this, result, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        if (closing.IsCancellationRequested) return;
        RefreshState();
        status.Text = result;
    }

    private void Apply(bool add)
    {
        if (add && target.CompatibilityWarning is string warning &&
            MessageBox.Show(this, warning + "\n\nContinue installing?", Text, MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try
        {
            UseWaitCursor = true;
            target.Apply(add);
            RefreshState();
            if (add) VerifyForClient();
            else status.Text = $"Removed RevitMCP. You can remove the {Target.ServerName} entry from your MCP client.";
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"{error.Message}\n\nIf files are in use, close Revit and your MCP client and retry.",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { UseWaitCursor = false; }
    }

    private void Copy(string text, string confirmation)
    {
        if (!VerifyForClient()) return;
        try { Clipboard.SetText(text); status.Text = confirmation; }
        catch (Exception error) { MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}
