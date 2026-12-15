using System.Text;
using System.Text.Json;
using RevitMCP;

internal static class BimChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        foreach (var access in Enum.GetValues<AccessMode>())
        {
            bool readOnly = access == AccessMode.ReadOnly;
            bool code = access == AccessMode.Code;
            var calls = new List<Request>();
            Task<JsonElement> Echo(Request request, CancellationToken token)
            {
                calls.Add(request);
                return Task.FromResult(request.Arguments);
            }

            async Task<Dictionary<int, JsonElement>> Exchange(bool compact)
            {
                var input = new StringBuilder();
                void Send(int id, string method, object args) =>
                    input.AppendLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = args }));
                void Call(int id, string name, object arguments) =>
                    Send(id, "tools/call", new { name, arguments });
                Send(1, "initialize", new { protocolVersion = "2025-11-25" });
                Send(2, "tools/list", new { });
                if (compact)
                {
                    Send(3, "prompts/get", new { name = "reconstruct_house" });
                    Call(4, "bim_schedules", new { });
                    Call(5, "bim_elements", new { });
                    Call(6, "bim_views", new { });
                    Call(7, "bim_plans", new { });
                    Call(8, "bim_schedules", new { operation = "get_schedule_rows", help = true });
                    Call(9, "bim_schedules", new { operation = "get_schedule_rows",
                        input = new { schedule_id = 23, column_indices = new[] { 2, 0 } } });
                    Call(10, "bim_schedules", new { operation = "build_house" });
                    Call(11, "bim_plans", new { operation = "execute_revit_code" });
                    Call(12, "bim_views", new { operation = "list_schedules" });
                    Call(13, "bim_schedules", new { operation = "list_schedules", input = new { limit = 0 } });
                    Call(14, "bim_schedules", new { operation = "list_schedules", help = true, input = new { } });
                    Call(15, "bim_elements", new { input = new { } });
                    Call(16, "bim_elements", new { operation = "summarize_elements", input = new { group_by = "type" } });
                    Call(17, "bim_schedules", new { operation = "get_schedule_rows", input = new { column_indices = new[] { "a" } } });
                    Call(18, "list_schedules", new { });
                    Call(19, "bim_elements", new { operation = "get_active_selection" });
                    Call(20, "bim_elements", new { help = true });
                    Call(21, "bim_plans", new { help = true });
                    Call(22, "bim_views", new { help = true });
                    Call(23, "bim_schedules", new { help = true });
                }
                if (!code) Call(24, "execute_revit_code", new { mode = "preview", code = "return null;" });
                if (readOnly) Call(25, "build_house", new { });
                void Filter(int id, object where)
                {
                    var args = new { category_name = "OST_Doors", where };
                    if (compact) Call(id, "bim_elements", new { operation = "filter_elements", input = args });
                    else Call(id, "filter_elements", args);
                }
                Filter(26, new { parameter_name = "Fire Rating", state = "blank" });
                Filter(27, new { parameter_name = "ALL_MODEL_MARK", state = "value", value = "001" });
                Filter(28, new { parameter_name = "Fire Rating", state = "value" });
                Filter(29, new { parameter_name = "Fire Rating", state = "blank", value = "90" });
                Filter(30, new { parameter_name = "  ", state = "ambiguous" });
                Filter(31, new { parameter_name = "Mark", state = "value", value = "  " });
                Filter(32, new { parameter_name = "Mark", state = "other" });
                Filter(33, new { parameter_name = "Mark", state = "missing", code = "bad" });
                using var request = new MemoryStream(Encoding.UTF8.GetBytes(input.ToString()));
                using var replies = new MemoryStream();
                await new McpServer(Echo, access, null, compact).RunAsync(request, replies);
                return Encoding.UTF8.GetString(replies.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToDictionary(row => row.GetProperty("id").GetInt32());
            }

            var expanded = await Exchange(false);
            var direct = expanded[2].GetProperty("result").GetProperty("tools");
            check(calls.Count == 2 && calls.All(c => c.Name == "filter_elements"), "direct filter rejects invalid conditions");
            calls.Clear();
            var rpc = await Exchange(true);
            JsonElement Result(int i) => rpc[i].GetProperty("result");
            JsonElement Data(int i) => Result(i).GetProperty("structuredContent");
            var compact = Result(2).GetProperty("tools");
            var wanted = direct.EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
            foreach (var topic in compact.EnumerateArray())
            {
                var name = topic.GetProperty("name").GetString()!;
                if (!name.StartsWith("bim_", StringComparison.Ordinal))
                {
                    check(wanted.Remove(name, out var spec) && spec.GetRawText() == topic.GetRawText(), $"unchanged {name}");
                    continue;
                }
                var help = Enumerable.Range(4, 4).Select(Data).Single(d => d.GetProperty("topic").ValueEquals(name));
                var members = help.GetProperty("operations").EnumerateArray().ToArray();
                var index = Enumerable.Range(20, 4).Select(Data).Single(d => d.GetProperty("topic").ValueEquals(name));
                var summary = index.GetProperty("operations").EnumerateArray().ToArray();
                check(summary.Length == members.Length && index.GetRawText().Length < help.GetRawText().Length &&
                    summary.Zip(members).All(pair =>
                    {
                        var schema = pair.Second.GetProperty("inputSchema");
                        return !pair.First.TryGetProperty("inputSchema", out _) &&
                            pair.First.GetProperty("operation").ValueEquals(pair.Second.GetProperty("operation").GetString()) &&
                            pair.First.GetProperty("inputs").EnumerateArray().Select(p => p.GetString()).SequenceEqual(
                                schema.GetProperty("properties").EnumerateObject().Select(p => p.Name)) &&
                            pair.First.GetProperty("required").GetRawText() ==
                                (schema.TryGetProperty("required", out var required) ? required.GetRawText() : "[]");
                    }), $"{name} index lists only valid fields and required inputs");
                var names = topic.GetProperty("inputSchema").GetProperty("properties").GetProperty("operation").GetProperty("enum");
                check(members.Select(m => m.GetProperty("operation").GetString()).SequenceEqual(names.EnumerateArray().Select(n => n.GetString()))
                    && members.All(m => wanted.Remove(m.GetProperty("operation").GetString()!, out var spec)
                        && spec.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean()
                        && spec.GetProperty("description").GetString() == m.GetProperty("description").GetString()
                        && spec.GetProperty("inputSchema").GetRawText() == m.GetProperty("inputSchema").GetRawText()), $"{name} exactly matches direct read schemas");
            }
            check(wanted.Count == 0 && compact.GetRawText().Length < 0.6 * direct.GetRawText().Length,
                $"all operations reachable once, compact catalog under 60% of direct, readOnly={readOnly}");
            foreach (var exchange in new[] { rpc, expanded })
            {
                if (!code) check(exchange[24].GetProperty("error").GetProperty("code").GetInt32() == -32602,
                    $"{access} rejects direct C# before dispatch");
                if (readOnly) check(exchange[25].GetProperty("error").GetProperty("code").GetInt32() == -32602,
                    "read-only rejects builds before dispatch");
            }
            check(compact.ToString().Contains("execute_revit_code") == code && !compact.ToString().Contains("build_house") == readOnly
                && Result(3).ToString().Contains("bim_plans") && !Result(3).ToString().Contains("build_house") == readOnly,
                "compact tools and plan instructions respect connection permissions");
            var focus = Data(8).GetProperty("operations");
            check(focus.GetArrayLength() == 1 && focus[0].GetProperty("operation").ValueEquals("get_schedule_rows"),
                "request one operation schema");
            check(calls.Count == 4 && calls[2].Name == "filter_elements" && calls[3].Name == "filter_elements" &&
                Data(26).GetProperty("where").GetProperty("state").ValueEquals("blank") &&
                Data(27).GetProperty("where").GetProperty("value").ValueEquals("001") &&
                Enumerable.Range(26, 2).All(i => Result(i).GetRawText() == expanded[i].GetProperty("result").GetRawText()) &&
                Enumerable.Range(28, 6).All(i => Result(i).GetProperty("isError").GetBoolean()
                    && expanded[i].GetProperty("result").GetProperty("isError").GetBoolean()),
                "compact and direct filters preserve values and reject malformed conditions");
            check(calls.Count == 4 && calls[0].Name == "get_schedule_rows" && Data(9).GetProperty("column_indices")[0].GetInt32() == 2
                && calls[1].Name == "get_active_selection" && Data(19).GetRawText() == "{}",
                "only valid calls reach Revit and keep their inputs");
            check(Enumerable.Range(10, 8).All(i => Result(i).GetProperty("isError").GetBoolean())
                && rpc[18].GetProperty("error").GetProperty("code").GetInt32() == -32602,
                "reject writes, unknown fields, cross-topic calls and invalid inputs before dispatch");
        }
    }
}
