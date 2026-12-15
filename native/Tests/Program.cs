using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using RevitMCP;
using RevitMCP.Addin;

internal static class Tests
{
    private static int checks;
    private static void Check(bool condition, string caption)
    {
        if (!condition) throw new Exception($"Failed: {caption}");
        Console.WriteLine($"ok  {caption}");
        checks++;
    }

    public static async Task Main(string[] args)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        if (args is ["--child", var name, var server])
        {
            using var pipe = await Connect(name, stop.Token);
            Peer.CheckServer(pipe, int.Parse(server));
            await Write(pipe, "get_revit_project_info", stop.Token);
            var reply = await Protocol.ReadAsync(pipe, Protocol.ReplyLimit, stop.Token);
            if (!reply.AsSpan().SequenceEqual("""{"title":"Project1"}"""u8)) throw new InvalidDataException();
            return;
        }
        await TestFrames(stop.Token);
        await TestPipe(stop.Token);
        await TestQueue(stop.Token);
        await TestMcp();
        await TestAmbiguousMessages();
        await TestCancellation();
        await TestSample();
        await BimChecks.RunAsync(Check);
        SwingChecks.Run();
        PlanChecks.Run();
        StoryChecks.Run(Check);
        GeometryChecks.Run(Check);
        Console.WriteLine($"{checks} offline checks passed.");
    }

    private static async Task TestQueue(CancellationToken stop)
    {
        var request = new Request("get_revit_project_info", McpServer.Empty);
        var queue = new RevitQueue(150);
        var blocked = Enumerable.Range(0, 16).Select(i => queue.Enqueue(request, i.ToString(), stop)).ToArray();
        var replies = await Task.WhenAll(blocked).WaitAsync(TimeSpan.FromSeconds(3), stop);
        Check(replies.All(r => JsonSerializer.Deserialize<JsonElement>(r).GetProperty("is_error").GetBoolean()),
            "queued requests expire without a Revit callback");

        var running = queue.Enqueue(request, "started", stop);
        var work = queue.Take() ?? throw new Exception("Expired requests still occupy the queue.");
        Check(work.Session == "started", "expired requests release queue capacity and cannot run later");
        using var client = new CancellationTokenSource();
        var cancelled = queue.Enqueue(request, "disconnected", client.Token);
        client.Cancel();
        await cancelled.WaitAsync(stop);
        Check(queue.Take() == null, "a disconnected client leaves no queued work");
        await Task.Delay(300, stop);
        Check(!running.IsCompleted, "queue deadline cannot time out started work");
        work.Reply.SetResult([42]);
        Check((await running.WaitAsync(stop)) is [42], "started work returns its actual reply");

        var stalled = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await RevitMCP.Program.DoctorAsync((_, _) => stalled.Task, TimeSpan.FromMilliseconds(150)).WaitAsync(stop);
            throw new Exception("Unresponsive diagnostic did not time out.");
        }
        catch (TimeoutException e)
        {
            Check(e.Message.Contains("Revit dialog") && e.Message.Contains("--doctor"), "bounded diagnostic explains a busy UI");
        }
        finally { stalled.TrySetResult(McpServer.Empty); }
    }

    private static async Task TestFrames(CancellationToken token)
    {
        using var stream = new MemoryStream();
        await Protocol.WriteAsync(stream, "Étages"u8.ToArray(), 20, token);
        stream.Position = 0;
        Check(Encoding.UTF8.GetString(await Protocol.ReadAsync(stream, 20, token)) == "Étages", "UTF-8 byte lengths");
        foreach (var size in new[] { -1, 0, Protocol.RequestLimit + 1 })
        {
            using var invalid = new MemoryStream(BitConverter.GetBytes(size));
            try { await Protocol.ReadAsync(invalid, Protocol.RequestLimit, token); throw new Exception("unbounded read"); }
            catch (InvalidDataException) { Check(true, $"reject length {size}"); }
        }
        using var cut = new MemoryStream([10, 0, 0, 0, 65]);
        try { await Protocol.ReadAsync(cut, 20, token); throw new Exception("truncated frame"); }
        catch (EndOfStreamException) { Check(true, "reject interrupted frame"); }
    }

    private static async Task<NamedPipeClientStream> Connect(string name, CancellationToken token)
    {
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        await client.ConnectAsync(token);
        return client;
    }
    private static Task Write(Stream stream, string name, CancellationToken token) =>
        Protocol.WriteAsync(stream, JsonSerializer.SerializeToUtf8Bytes(new Request(name, McpServer.Empty)),
            Protocol.RequestLimit, token);

    private static async Task TestPipe(CancellationToken token)
    {
        string name = "RevitMCP.test." + Guid.NewGuid().ToString("N");
        string exe = Environment.ProcessPath!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        async Task<byte[]> Dispatch(Request request, string id, CancellationToken client)
        {
            Interlocked.Increment(ref calls);
            if (request.Name == "wait")
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, client); }
                finally { cancelled.TrySetResult(); }
            }
            return """{"title":"Project1"}"""u8.ToArray();
        }
        using var server = new PipeServer(name, exe, Dispatch, _ => { });
        server.Start();
        using (var child = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { "--child", name, Environment.ProcessId.ToString() }
        })!)
        {
            await child.WaitForExitAsync(token);
            if (child.ExitCode != 0)
                throw new Exception($"{exe} exited {child.ExitCode}. {await child.StandardError.ReadToEndAsync(token)}");
            Check(calls == 1, "separate Windows processes and both peer checks");
        }
        using (var pipe = await Connect(name, token))
        {
            try { Peer.CheckServer(pipe, -1); throw new Exception("wrong server"); }
            catch (UnauthorizedAccessException) { Check(true, "reject wrong server PID"); }
            await Write(pipe, "wait", token);
            await started.Task.WaitAsync(token);
        }
        await cancelled.Task.WaitAsync(token);
        Check(true, "client disconnect cancels pending operation");
        using var denied = new PipeServer(name + ".denied", exe + ".other", Dispatch, _ => { });
        denied.Start();
        using var rogue = await Connect(name + ".denied", token);
        try
        {
            await Write(rogue, "untrusted", token);
            await Protocol.ReadAsync(rogue, 1000, token);
            throw new Exception("wrong peer was admitted");
        }
        catch (IOException) { Check(calls == 2, "reject wrong client executable before dispatch"); }
        Check(server.Failure == null && denied.Failure == null, "listeners remain healthy");
    }

    private static async Task TestSample()
    {
        const string id = "4232--523";
        Check(RevitMCP.Program.SamplePid(id) == 4232, "sample target supports signed document hashes");
        foreach (string bad in new[] { "0-123", "123", "0123-456", "1-2-3", "123-456 " })
        {
            try { RevitMCP.Program.SamplePid(bad); throw new Exception($"Accepted {bad}"); }
            catch (ArgumentException) { }
        }
        Check(true, "sample target rejects ambiguous IDs");
        var commit = JsonSerializer.SerializeToElement(new { mode = "commit", preview_token = new string('7', 64) });
        var auto = new PlanSession(id);
        var authorized = auto.Expand(commit);
        HouseCatalog.Host.Validate(authorized);
        Check(authorized.GetProperty("auto_document_id").ValueEquals(id) &&
            !new PlanSession().Expand(commit).TryGetProperty("auto_document_id", out _), "only launch settings grant automatic build");
        try { HouseCatalog.Build.Validate(authorized); throw new Exception("Exposed automatic mode as public input."); }
        catch (ArgumentException) { Check(true, "MCP tools cannot opt in to automatic building"); }
        try { auto.Expand(commit); throw new Exception("Reused the launch permission."); }
        catch (InvalidOperationException) { Check(true, "one automatic attempt per connection"); }
        var project = new { document_id = id, file_path = "", is_family_document = false, is_read_only = false };
        int builds = 0;
        Task<JsonElement> Call(Request request, CancellationToken token)
        {
            if (request.Name == "get_revit_project_info")
                return Task.FromResult(JsonSerializer.SerializeToElement(project));
            HouseCatalog.Sample.Validate(request.Arguments);
            if (request.Name != "build_alder_bend" || request.Arguments.GetProperty("document_id").GetString() != id)
                throw new Exception("Unexpected request");
            builds++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new { transaction = "Committed" }));
        }

        foreach (var other in new[] { project with { document_id = "4232-5" }, project with { file_path = "office.rvt" },
            project with { is_family_document = true }, project with { is_read_only = true } })
        {
            project = other;
            try { await RevitMCP.Program.BuildSampleAsync(id, Call); throw new Exception("Expected refusal"); }
            catch (InvalidOperationException) { }
        }
        Check(builds == 0, "changed, saved, family and read-only projects never see a build request");
        project = project with { is_read_only = false };
        await RevitMCP.Program.BuildSampleAsync(id, Call);
        Check(builds == 1, "exact document sends one fixed build");
        try
        {
            HouseCatalog.Sample.Validate(JsonSerializer.SerializeToElement(new { document_id = id, code = "return 1;" }));
            throw new Exception("Untrusted sample input");
        }
        catch (ArgumentException) { Check(true, "sample cannot carry a code body"); }
        const string requests = """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"build_alder_bend","arguments":{"document_id":"4232--523"}}}
            """;
        foreach (bool compact in new[] { true, false })
        foreach (bool readOnly in new[] { true, false })
        {
            var rpc = new McpServer(Call, readOnly ? AccessMode.ReadOnly : AccessMode.Code, null, compact);
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(requests + "\n"));
            using var output = new MemoryStream();
            await rpc.RunAsync(input, output);
            Check(builds == 1 && Encoding.UTF8.GetString(output.ToArray()).Contains("Unknown or disabled tool"),
                $"MCP cannot invoke CLI sample (compact={compact}, read-only={readOnly})");
        }
    }

    private static async Task TestAmbiguousMessages()
    {
        int calls = 0;
        Task<JsonElement> Dispatch(Request request, CancellationToken token)
        {
            calls++;
            return Task.FromResult(McpServer.Empty);
        }
        const string lines = """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}
            {"jsonrpc":"2.0","id":2,"method":"ping","method":"tools/call","params":{"name":"list_levels"}}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_active_view_info","na\u006de":"list_levels"}}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_element_properties","arguments":{"element_ids":[1],"element_ids":[2]}}}
            {"jsonrpc":"2.0","id":"\uD800","method":"tools/call","params":{"name":"list_levels"}}
            {"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"list_levels"}}
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(lines + "\n"));
        using var output = new MemoryStream();
        await new McpServer(Dispatch, AccessMode.Code, null).RunAsync(input, output);
        var replies = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Check(calls == 1 && replies.Length == 6 && replies[5].GetProperty("id").GetInt32() == 6 &&
            replies.Skip(1).Take(4).All(row => row.GetProperty("error").GetProperty("code").GetInt32() == -32700),
            "reject duplicate methods, names, nested arguments and invalid Unicode, then process the next request");
        foreach (var bad in new[] { """{"Name":"one","Name":"two","Arguments":{}}""",
            """{"Name":"one","Arguments":{},"Extra":0}""", """{"Name":"one","Arguments":null}""" })
        {
            try { Protocol.ParseRequest(Encoding.UTF8.GetBytes(bad)); throw new Exception("Invalid pipe request"); }
            catch (JsonException) { Check(true, "reject ambiguous or malformed pipe frame"); }
        }
    }

    private sealed class ObserveEnd(byte[] bytes, Action beforeEnd) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position == Length) beforeEnd();
            return base.ReadAsync(buffer, token);
        }
    }

    private static async Task TestCancellation()
    {
        const string init = """{"jsonrpc":"2.0","id":"init","method":"initialize","params":{"protocolVersion":"2025-11-25"}}""";
        const string ping = """{"jsonrpc":"2.0","id":"alive","method":"ping"}""";
        static string Call(string key) =>
            $$"""{"jsonrpc":"2.0","id":{{key}},"method":"tools/call","params":{"name":"list_levels"} }""";
        static string Cancel(string key) =>
            $$"""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":{{key}}} }""";

        async Task<(bool Cancelled, int Started, string Output)> Run(IEnumerable<string> lines)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            CancellationToken first = default;
            int calls = 0;
            bool observed = false;
            async Task<JsonElement> Stall(Request request, CancellationToken token)
            {
                if (++calls == 1) first = token;
                await Task.Delay(Timeout.Infinite, token).WaitAsync(timeout.Token);
                return McpServer.Empty;
            }
            var bytes = Encoding.UTF8.GetBytes(string.Join('\n', lines.Prepend(init).Append(ping)) + "\n");
            // EOF also cancels calls. Observe the token first to prove the notification worked.
            using var input = new ObserveEnd(bytes, () => observed = first.IsCancellationRequested);
            using var output = new MemoryStream();
            await new McpServer(Stall, AccessMode.ReadOnly, null).RunAsync(input, output);
            return (observed, calls, Encoding.UTF8.GetString(output.ToArray()));
        }

        var escaped = await Run([Call("\"pl\\u0061n\""), Call("\"plan\""), Cancel("\"plan\"")]);
        var full = await Run(Enumerable.Range(1, 33).Select(i => Call(i.ToString()))
            .Concat(Enumerable.Range(1, 32).Reverse().Select(i => Cancel(i.ToString()))));
        Console.WriteLine($"Cancellation on escaped ID {escaped.Cancelled}, full queue {full.Cancelled}, started {full.Started}");
        Check(escaped.Cancelled && escaped.Started == 1 && escaped.Output.Contains("Duplicate request id."),
            "escaped and literal spellings refer to the same in-flight request");
        Check(full.Cancelled && full.Started == 1 && full.Output.Contains("Too many pending") &&
            full.Output.Contains("alive"), "cancel and ping remain available at capacity");
    }

    private static async Task TestMcp()
    {
        int invoked = 0;
        Task<JsonElement> Fake(Request request, CancellationToken token)
        {
            invoked++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                title = "試験", captures = new[] { new { view = "active", mime_type = "image/png", data = "AQID" } }
            }));
        }
        var rpc = new McpServer(Fake, AccessMode.ReadOnly, null);
        var lines = """
            {
            {"jsonrpc":"2.0","id":1,"method":"tools/list"}
            {"jsonrpc":"2.0","id":"hello","method":"initialize","params":{"protocolVersion":"2025-11-25"}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"execute_revit_code","arguments":{"code":"return null;"}}}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_revit_project_info","arguments":{"extra":false}}}
            {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"capture_revit_view","arguments":{"pixel_size":2099}}}
            {"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"get_element_properties","arguments":{"element_ids":[true]}}}
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"capture_revit_view","arguments":{"capture":"active"}}}
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(lines + "\n" + new string('a', Protocol.RequestLimit + 1) +
            "\n" + """{"jsonrpc":"2.0","id":8,"method":"ping"}""" + "\n"));
        using var output = new MemoryStream();
        await rpc.RunAsync(input, output);
        var rows = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        Check(rows.Length == 11 && rows[0].GetProperty("error").GetProperty("code").GetInt32() == -32700,
            "parse error recovery and no reply to notifications");
        Check(rows[1].TryGetProperty("error", out _) && rows[2].GetProperty("id").GetString() == "hello", "initialization and string IDs");
        Check(!rows[3].ToString().Contains("execute_revit_code") && rows[4].TryGetProperty("error", out _),
            "read-only server hides and rejects code");
        Check(rows.Skip(5).Take(3).All(row => row.GetProperty("result").GetProperty("isError").GetBoolean()) && invoked == 1,
            "unexpected fields, invalid bounds and item types never reach Revit");
        var image = rows[8].GetProperty("result");
        Check(image.GetProperty("content")[1].GetProperty("data").GetString() == "AQID"
            && !image.GetProperty("content")[0].GetProperty("text").GetString()!.Contains("AQID")
            && image.GetProperty("structuredContent").GetProperty("title").GetString() == "試験",
            "native MCP image without base64 in text or structured content");
        Check(rows[9].TryGetProperty("error", out _) && rows[10].TryGetProperty("result", out _),
            "oversize line rejected and next request accepted");

        foreach (bool readOnly in new[] { true, false })
        {
            var messages = """
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}
                {"jsonrpc":"2.0","id":2,"method":"prompts/list"}
                {"jsonrpc":"2.0","id":3,"method":"prompts/get","params":{"name":"reconstruct_house","arguments":{}}}
                {"jsonrpc":"2.0","id":4,"method":"prompts/get","params":{"name":"reconstruct_house","arguments":{"path":"test"}}}
                """;
            using var request = new MemoryStream(Encoding.UTF8.GetBytes(messages + "\n"));
            using var replies = new MemoryStream();
            await new McpServer(Fake, readOnly ? AccessMode.ReadOnly : AccessMode.Code, null).RunAsync(request, replies);
            var result = Encoding.UTF8.GetString(replies.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            var prompt = result[2].GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()!;
            Check(result[0].GetProperty("result").GetProperty("capabilities").TryGetProperty("prompts", out _)
                && result[1].GetProperty("result").GetProperty("prompts")[0].GetProperty("name").ValueEquals("reconstruct_house")
                && prompt.Contains("check_house_plan") && prompt.Contains("build_house") == !readOnly
                && result[3].TryGetProperty("error", out _) && invoked == 1, $"drawing prompt, readOnly={readOnly}");
        }
    }
}
