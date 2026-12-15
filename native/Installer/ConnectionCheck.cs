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

    internal static async Task<string> RunAsync(string command, AccessMode access, bool compact, bool preview,
        CancellationToken stop)
    {
        if (preview && access != AccessMode.Code) throw new InvalidOperationException("Select the C# access mode to test a script.");
        var utf8 = new UTF8Encoding(false);
        var start = new ProcessStartInfo(command)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, StandardInputEncoding = utf8,
            RedirectStandardOutput = true, StandardOutputEncoding = utf8
        };
        foreach (var flag in Target.LaunchArgs(access, compact)) start.ArgumentList.Add(flag);
        using var bridge = Process.Start(start) ?? throw new IOException("Could not start the installed bridge.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = deadline.Token;
        int id = 0;
        async Task<JsonElement> Request(string method, object parameters, int seconds = 12)
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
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
            var result = await Request("tools/call", new { name, arguments }, name == "execute_revit_code" ? 175 : 12);
            var data = result.GetProperty("structuredContent");
            if (result.GetProperty("isError").GetBoolean())
                throw new InvalidOperationException(data.GetProperty("error").GetString());
            return data;
        }
        try
        {
            await Request("initialize", new { protocolVersion = "2025-11-25", capabilities = new { },
                clientInfo = new { name = "RevitMCP Setup", version = "1" } });
            await bridge.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            var tools = (await Request("tools/list", new { })).GetProperty("tools")
                .EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToHashSet();
            if (!tools.Contains("get_revit_project_info") || !tools.Contains("list_levels") ||
                tools.Contains("execute_revit_code") != (access == AccessMode.Code) ||
                tools.Contains("build_house") != (access != AccessMode.ReadOnly) ||
                !tools.Contains(compact ? "bim_schedules" : "list_schedules"))
                throw new InvalidOperationException("The installed tools do not match the selected settings. Run Update or repair.");
            return await VerifyAsync(Call, preview);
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
