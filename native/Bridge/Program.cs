using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace RevitMCP;

internal static class Program
{
    private static readonly string Help = $"""
        RevitMCP for Revit {Target.Year}
          RevitMCP.exe --stdio [--pid 1234] [--read-only | --no-code | --allow-code] [--discover | --compact | --direct] [--notes] [--defer-after seconds] [--workflows file.json]
          RevitMCP.exe --stdio --auto-build <document_id> [--discover | --compact | --direct]
          RevitMCP.exe --stdio --auto-edit <document_id> [--discover | --compact | --direct]
          RevitMCP.exe --doctor [--pid 1234]
          RevitMCP.exe --build-sample <document_id>
          RevitMCP.exe --config [--pid 1234] [--read-only | --no-code | --allow-code] [--discover | --compact | --direct] [--notes] [--defer-after seconds] [--workflows file.json]
          RevitMCP.exe --check-plan plan.json [--png review.png]
          RevitMCP.exe --version

        Use --stdio in your MCP client. Use --doctor to test the connection.
        --build-sample places Alder Bend immediately in the named empty, unsaved project. One Undo step.
        --read-only omits edits, UI changes and C# in this server process.
        --no-code keeps reviewed model edits and disables C# in this process.
        --auto-edit permits typed BIM commits for one open document without a popup.
        It requires a preview token, disables C# and never authorizes build_house.
        --auto-build accepts one typed commit attempt in the named empty unsaved project.
        It requires a fresh preview and disables C#. Get the current ID with --doctor.
        --allow-code exposes C# with Revit review. This flag never grants trust.
        --notes enables local encrypted project and user notes. Session notes need no flag.
        --defer-after returns a job ID for Revit calls still running after 1 to 120 seconds. Use revit_job for the result.
        --workflows reads a local library of named BIM previews at startup. Requires --discover and model access.
        --discover finds operations on demand. --compact groups them by topic. --direct lists each operation.
        --config defaults to --no-code --discover. Existing bare --stdio clients keep
        direct tools and reviewed C# for compatibility.
        """;

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        int? pid = null;
        string? autoBuild = null, autoEdit = null;
        bool notes = false;
        int deferAfter = 0;
        AccessMode? access = null;
        ToolMode? tools = null;
        string? mode = null, library = null;
        try
        {
            if (args is ["--version"])
            {
                string product = Target.Year == 2025 ? "Revit 2025 (.NET 8)" : $"Revit {Target.Year}";
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    version = Target.Version,
                    revit_year = Target.Year,
                    product
                }));
                return 0;
            }
            if (args is ["--build-sample", var id])
            {
                using var sampleLink = new RevitLink(SamplePid(id));
                var sample = await BuildSampleAsync(id, sampleLink.CallAsync);
                Console.WriteLine(sample.GetRawText());
                return sample.TryGetProperty("transaction", out var state) && state.ValueEquals("Committed") ? 0 : 1;
            }
            if (args is ["--check-plan", _, ..] && (args.Length == 2 || args is [_, _, "--png", _]))
            {
                var file = new FileInfo(args[1]);
                if (file.Length > Protocol.RequestLimit) throw new ArgumentException("Plan exceeds 512 KiB.");
                var plan = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file.FullName));
                var review = PlanReader.Inspect(plan);
                if (args.Length == 4)
                {
                    var png = PlanDrawing.Draw(review.Plan);
                    using var output = new FileStream(args[3], FileMode.CreateNew, FileAccess.Write);
                    output.Write(png);
                }
                Console.WriteLine(JsonSerializer.Serialize(PlanSession.Report(review), new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--help" or "-h":
                        Console.WriteLine(Help);
                        return 0;
                    case "--config" or "--doctor" or "--stdio" when mode == null:
                        mode = args[i];
                        break;
                    case "--defer-after" when deferAfter == 0 && i + 1 < args.Length &&
                        int.TryParse(args[++i], out var seconds) && seconds is >= 1 and <= 120:
                        deferAfter = seconds;
                        break;
                    case "--workflows" when library == null && i + 1 < args.Length:
                        library = Path.GetFullPath(args[++i]);
                        break;
                    case "--notes" when !notes:
                        notes = true;
                        break;
                    case "--auto-edit" when autoEdit == null && i + 1 < args.Length:
                        autoEdit = args[++i];
                        break;
                    case "--auto-build" when autoBuild == null && i + 1 < args.Length:
                        autoBuild = args[++i];
                        break;
                    case "--read-only" or "--no-code" or "--allow-code" when access == null:
                        access = args[i] switch
                        {
                            "--read-only" => AccessMode.ReadOnly,
                            "--allow-code" => AccessMode.Code,
                            _ => AccessMode.Model
                        };
                        break;
                    case "--discover" or "--compact" or "--direct" when tools == null:
                        tools = args[i] switch
                        {
                            "--discover" => ToolMode.Discover,
                            "--compact" => ToolMode.Compact,
                            _ => ToolMode.Direct
                        };
                        break;
                    case "--pid" when pid == null && i + 1 < args.Length &&
                        int.TryParse(args[++i], out var n) && n > 0:
                        pid = n;
                        break;
                    default:
                        throw new ArgumentException(Help);
                }
            }
            if ((notes || deferAfter != 0) && mode is not ("--stdio" or "--config")) throw new ArgumentException(Help);
            if (autoEdit != null)
            {
                int target = SamplePid(autoEdit);
                if (mode != "--stdio" || autoBuild != null || (pid != null && pid != target) || access is AccessMode.Code or AccessMode.ReadOnly)
                    throw new ArgumentException("Use --stdio --auto-edit <document_id> alone, with C# disabled.");
                pid = target;
                access = AccessMode.Model;
            }
            if (autoBuild != null)
            {
                int target = SamplePid(autoBuild);
                if (mode != "--stdio" || (pid != null && pid != target) || access is AccessMode.Code or AccessMode.ReadOnly)
                    throw new ArgumentException("Use --stdio --auto-build <document_id> for one project, with C# disabled.");
                pid = target;
                access = AccessMode.Model;
            }
            IReadOnlyDictionary<string, SavedWorkflow>? workflows = null;
            if (library != null)
            {
                tools ??= ToolMode.Discover;
                if (mode is not ("--stdio" or "--config") || tools != ToolMode.Discover || access == AccessMode.ReadOnly)
                    throw new ArgumentException("Use --workflows file.json with --discover and model access.");
                workflows = SavedWorkflow.Load(library);
            }
            if (mode == "--config")
            {
                var flags = Target.LaunchArgs(access ?? AccessMode.Model, tools ?? ToolMode.Discover, pid, deferAfter);
                if (notes) flags = [.. flags, "--notes"];
                if (library != null) flags = [.. flags, "--workflows", library];
                var entry = new { command = Environment.ProcessPath, args = flags };
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    mcpServers = new Dictionary<string, object> { [Target.ServerName] = entry }
                }, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            using var link = new RevitLink(pid);
            if (mode == "--doctor")
            {
                var elapsed = Stopwatch.StartNew();
                var info = await DoctorAsync(link.CallAsync, TimeSpan.FromSeconds(5));
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    pid = link.Pid,
                    connection_ms = elapsed.ElapsedMilliseconds,
                    project = info
                }, new JsonSerializerOptions { WriteIndented = true }));
                return info.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True ? 1 : 0;
            }

            if (mode == null && !Console.IsInputRedirected) { Console.WriteLine(Help); return 0; }
            var server = new McpServer(link.CallAsync, access ?? (tools == ToolMode.Discover ? AccessMode.Model : AccessMode.Code), pid, tools ?? ToolMode.Direct, autoBuild, autoEdit, notes, deferAfter, workflows);
            await server.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput());
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    internal static int SamplePid(string id)
    {
        int separator = id.IndexOf('-');
        if (separator <= 0 || !int.TryParse(id.AsSpan(0, separator), out int pid) || pid <= 0)
            throw new ArgumentException("Use the document_id returned by --doctor.");
        var suffix = id.AsSpan(separator + 1);
        if (id.AsSpan(0, separator).ToString() != pid.ToString())
            throw new ArgumentException("Use the document_id returned by --doctor.");
        bool isHexNonce = suffix.Length == 16;
        if (isHexNonce)
            foreach (char c in suffix)
                if (c is not ((>= '0' and <= '9') or (>= 'A' and <= 'F'))) { isHexNonce = false; break; }
        bool isSignedHash = !isHexNonce && int.TryParse(suffix, out int hash) && id == $"{pid}-{hash}";
        if (!isHexNonce && !isSignedHash)
            throw new ArgumentException("Use the document_id returned by --doctor.");
        return pid;
    }

    internal static async Task<JsonElement> BuildSampleAsync(string id,
        Func<Request, CancellationToken, Task<JsonElement>> call)
    {
        var project = await call(new("get_revit_project_info", McpServer.Empty), CancellationToken.None);
        if (project.TryGetProperty("is_error", out _)) return project;
        if (project.GetProperty("document_id").GetString() != id || project.GetProperty("file_path").GetString() != "" ||
            project.GetProperty("is_read_only").GetBoolean() || project.GetProperty("is_family_document").GetBoolean())
            throw new InvalidOperationException("Select the requested new, writable, unsaved project. No build requested.");
        return await call(new(HouseCatalog.Sample.Name, JsonSerializer.SerializeToElement(new { document_id = id })),
            CancellationToken.None);
    }

    internal static async Task<JsonElement> DoctorAsync(
        Func<Request, CancellationToken, Task<JsonElement>> read, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        var token = deadline.Token;
        try
        {
            // Process selection can run synchronously before the first pipe await.
            var probe = Task.Run(() => read(new("get_revit_project_info", McpServer.Empty), token), token);
            return await probe.WaitAsync(token);
        }
        // RevitLink can wrap pipe cancellation in an IOException. This probe
        // only reads project info, so an unknown edit warning would mislead.
        catch (Exception e) when (deadline.IsCancellationRequested && e is (OperationCanceledException or IOException))
        {
            throw new TimeoutException($"Revit did not answer --doctor within {timeout.TotalSeconds:g} seconds. " +
                "Close any Revit dialog or finish the active command, then run --doctor again.", e);
        }
    }
}
