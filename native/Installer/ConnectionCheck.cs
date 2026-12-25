using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace RevitMCP.Setup;

// Exercise the installed MCP entry point in a fresh process. No test route
// in the add-in, no reused trust, and no path from a preview to a commit.
internal static class ConnectionCheck
{
    internal const string Sample = """
        var level = Level.Create(doc, 18.0);
        return new { id = level.Id.Value, elevation_ft = level.ProjectElevation };
        """;

    internal static async Task<string> RunAsync(string command, AccessMode access, ToolMode mode, bool preview,
        CancellationToken stop, int? pid = null, int deferAfter = 0)
    {
        if (preview && access == AccessMode.ReadOnly) throw new InvalidOperationException("Inspect only cannot run a write check.");
        var utf8 = new UTF8Encoding(false);
        var start = new ProcessStartInfo(command)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, StandardInputEncoding = utf8,
            RedirectStandardOutput = true, StandardOutputEncoding = utf8
        };
        foreach (var flag in Target.LaunchArgs(access, mode, pid, deferAfter)) start.ArgumentList.Add(flag);
        using var bridge = Process.Start(start) ?? throw new IOException("Could not start the installed bridge.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = deadline.Token;
        int id = 0;
        async Task<JsonElement> Request(string method, object parameters, int seconds = 12)
        {
            if (seconds > 0) deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
            string request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = ++id, method, @params = parameters });
            await bridge.StandardInput.WriteLineAsync(request.AsMemory(), token);
            var line = await bridge.StandardOutput.ReadLineAsync(token)
                ?? throw new IOException("The bridge closed. Check the installed .NET runtime and repair RevitMCP.");
            var reply = JsonSerializer.Deserialize<JsonElement>(line);
            if (reply.GetProperty("id").GetInt32() != id)
                throw new InvalidDataException("Unexpected MCP response.");
            if (reply.TryGetProperty("error", out var error))
                throw new InvalidOperationException(error.GetProperty("message").GetString());
            return reply.GetProperty("result");
        }
        async Task<JsonElement> Call(string name, object arguments)
        {
            if (mode == ToolMode.Discover && name == "list_levels")
            {
                arguments = new { operation = name, input = arguments };
                name = "revit_read";
            }
            // When jobs are enabled, let the add-in report the outcome of
            // its 30-second queue deadline, even if another client is busy.
            int seconds = name == "execute_revit_code" ? 175 : deferAfter > 0 ? 35 : 12;
            var result = await Request("tools/call", new { name, arguments }, seconds);
            while (true)
            {
                var data = result.GetProperty("structuredContent");
                if (result.GetProperty("isError").GetBoolean())
                    throw new InvalidOperationException(data.GetProperty("error").GetString());
                if (deferAfter == 0 || !data.TryGetProperty("job_id", out var job)) return data;
                // Wait on the same ticket. Keep the original deadline and
                // never issue the operation a second time.
                result = await Request("tools/call", new
                {
                    name = "revit_job", arguments = new { action = "result", job_id = job.GetString(), wait_seconds = 10 }
                }, seconds: 0);
            }
        }
        try
        {
            var initialization = await Request("initialize", new { protocolVersion = "2025-11-25", capabilities = new { },
                clientInfo = new { name = "RevitMCP Setup", version = "1" } });
            await bridge.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            var tools = (await Request("tools/list", new { })).GetProperty("tools")
                .EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToHashSet();
            bool matches = mode switch
            {
                ToolMode.Discover => tools.Contains("find_revit_tools") && tools.Contains("revit_read") &&
                    tools.Contains("revit_preview") == (access != AccessMode.ReadOnly) &&
                    tools.Contains("revit_action") == (access != AccessMode.ReadOnly),
                ToolMode.Compact => tools.Contains("list_levels") && tools.Contains("bim_project") && tools.Contains("bim_schedules"),
                _ => tools.Contains("list_levels") && tools.Contains("get_revit_diagnostics") && tools.Contains("list_schedules")
            };
            if (!matches || !initialization.GetProperty("serverInfo").GetProperty("version").ValueEquals(Target.Version) ||
                !tools.Contains("get_revit_project_info") || tools.Contains("revit_job") != (deferAfter > 0) ||
                tools.Contains("execute_revit_code") != (access == AccessMode.Code) ||
                tools.Contains("commit_bim_edit") != (access != AccessMode.ReadOnly))
                throw new InvalidOperationException("The installed tools do not match the selected settings. Run Update or repair.");
            if (mode == ToolMode.Discover)
            {
                var found = await Call("find_revit_tools", new { operation = "get_revit_diagnostics" });
                if (!found.GetProperty("tool").ValueEquals("revit_read"))
                    throw new InvalidOperationException("The installed bridge could not locate Revit diagnostics.");
            }
            return preview && access == AccessMode.Model
                ? await VerifyEditsAsync(Call, mode)
                : await VerifyAsync(Call, preview);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new TimeoutException("Revit did not respond. Check for open dialogs and inspect the project before trying again.");
        }
        finally
        {
            // Closing stdin ends this session, including its preview token and any trust.
            bridge.StandardInput.Close();
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await bridge.WaitForExitAsync(grace.Token); }
            catch (OperationCanceledException) { if (!bridge.HasExited) bridge.Kill(); }
        }
    }

    // Use the same diagnostic as an MCP client. This opens and rolls back an
    // empty transaction. It does not change the model or request script trust.
    internal static async Task<string> VerifyEditsAsync(Func<string, object, Task<JsonElement>> call, ToolMode mode)
    {
        var before = await call("get_revit_project_info", new { });
        string? document = before.GetProperty("document_id").GetString();
        if (string.IsNullOrEmpty(document) || before.GetProperty("is_read_only").GetBoolean())
            throw new InvalidOperationException("Open a writable document to test edit access.");
        const string operation = "get_revit_diagnostics";
        var input = new { check_write_context = true };
        var result = mode == ToolMode.Direct
            ? await call(operation, input)
            : await call(mode == ToolMode.Discover ? "revit_read" : "bim_project", new { operation, input });
        if (!result.GetProperty("project").GetProperty("document_id").ValueEquals(document) ||
            !result.GetProperty("editable").GetBoolean() || !result.GetProperty("write_probe").ValueEquals("rolled_back"))
            throw new InvalidOperationException("Could not confirm edit access. Finish any active Revit command and check the open document.");
        return $"Edit check passed in {before.GetProperty("document_title").GetString()}. Revit rolled back an empty transaction.";
    }

    internal static async Task<string> VerifyAsync(Func<string, object, Task<JsonElement>> call, bool preview)
    {
        var info = await call("get_revit_project_info", new { });
        string? doc = info.GetProperty("document_id").GetString();
        string? title = info.GetProperty("document_title").GetString();
        string version = $"Revit {info.GetProperty("revit_version").GetString()}";
        if (!preview) return doc == null ? $"Connected to {version}. Open a project to use model tools."
            : $"Connected to {version}. Active project: {title}.";
        if (string.IsNullOrEmpty(doc) || info.GetProperty("file_path").GetString() != "" ||
            info.GetProperty("is_family_document").GetBoolean() || info.GetProperty("is_read_only").GetBoolean())
            throw new InvalidOperationException("Open a new, unsaved project for this preview test. No script ran.");

        async Task<(long Id, string? Name, double Height, double Project)[]> Levels() =>
            (await call("list_levels", new { })).GetProperty("levels").EnumerateArray()
                .Select(x => (x.GetProperty("id").GetInt64(), x.GetProperty("name").GetString(),
                    x.GetProperty("elevation_ft").GetDouble(), x.GetProperty("project_elevation_ft").GetDouble()))
                .OrderBy(x => x.Item1).ToArray();
        var before = await Levels();
        if (before.Any(l => Math.Abs(l.Project - 18) < 1e-6))
            throw new InvalidOperationException("This project already has an 18 ft level. Use a new project. No script ran.");

        var run = await call("execute_revit_code", new { mode = "preview", code = Sample });
        var after = await Levels();
        var current = await call("get_revit_project_info", new { });
        var level = run.GetProperty("result");
        long id = level.GetProperty("id").GetInt64();
        if (run.GetProperty("mode").GetString() != "preview" || run.GetProperty("transaction").GetString() != "RolledBack" ||
            id <= 0 || !run.GetProperty("created_ids").EnumerateArray().Any(x => x.GetInt64() == id) ||
            Math.Abs(level.GetProperty("elevation_ft").GetDouble() - 18) > 1e-6 ||
            current.GetProperty("document_id").GetString() != doc || !before.SequenceEqual(after) || after.Any(l => l.Id == id))
            throw new InvalidOperationException("Could not verify the temporary level and rollback. Inspect the project before continuing.");
        return $"C# ran in {title}. Revit rolled back the 18 ft level (ID {id}). The original {before.Length} levels are unchanged.";
    }
}
