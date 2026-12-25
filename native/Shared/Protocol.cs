using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace RevitMCP;

// There is one in-flight call on each pipe. Closing the pipe cancels queued work
// and discards all trust and preview handles associated with this connection.
internal sealed record Request(string Name, JsonElement Arguments)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int DeferAfterSeconds { get; init; }

    // A note lookup cannot acknowledge a project change.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ImplicitProjectRead { get; init; }

    // Revit writes exports in one blocking call. Allow longer for a sheet set.
    internal bool IsExport => Name is "export_views_pdf" or "export_views_dwg";
    internal TimeSpan ReplyTimeout => TimeSpan.FromMinutes(IsExport ? 15 :
        Name is "execute_revit_code" or "build_house" or "commit_bim_edit" ? 6 : 3);
}

internal static class Protocol
{
    public const int RequestLimit = 512 * 1024;
    public const int ReplyLimit = 24 * 1024 * 1024;
    // A client left running during an update must never send a write using
    // the contract of a different add-in release.
    public static string PipeName(int pid) => $"RevitMCP.v1.{Target.Year}.{Target.Version}.{pid}";
    public static object Error(string message) => new { is_error = true, error = message };

    // Revit observes reads before the first project check. The bridge also
    // remembers the last confirmed project across a pipe reconnect.
    internal static JsonElement ProjectChanged(JsonElement reply, string? id, string? title)
    {
        var fields = reply.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        fields["project_changed"] = JsonSerializer.SerializeToElement(true);
        fields["previous_document_id"] = JsonSerializer.SerializeToElement(id);
        fields["previous_document_title"] = JsonSerializer.SerializeToElement(title);
        bool savedAs = id != null && reply.TryGetProperty("save_as", out var save) && save.ValueKind == JsonValueKind.Object &&
            save.TryGetProperty("from_document_id", out var prior) && prior.ValueEquals(id);
        fields["project_warning"] = JsonSerializer.SerializeToElement(savedAs
            ? "Save As changed the document ID. Confirm the new file, recheck IDs and read its journal before doing more work."
            : "The active document changed or was reopened. Stop and confirm the project. " +
              "Recheck IDs. Do not reuse sets, snapshots or previews. Check for earlier commits in the original project and any Save As copy.");
        return JsonSerializer.SerializeToElement(fields);
    }

    // JSON parsers can disagree on which duplicate key wins. Resolve no method,
    // tool, argument or approval token until the entire message is unambiguous.
    internal static JsonElement ParseMessage(byte[] bytes)
    {
        var root = JsonSerializer.Deserialize<JsonElement>(bytes);
        static void Check(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var field in value.EnumerateObject())
                    {
                        if (!names.Add(field.Name)) throw new JsonException("Duplicate JSON property.");
                        Check(field.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray()) Check(item);
                    break;
                case JsonValueKind.String:
                    // JsonElement defers decoding UTF-8 and escaped surrogate pairs.
                    _ = value.GetString();
                    break;
            }
        }
        try { Check(root); }
        catch (InvalidOperationException e) { throw new JsonException("Invalid JSON text.", e); }
        return root;
    }

    internal static Request ParseRequest(byte[] bytes)
    {
        var message = ParseMessage(bytes);
        if (message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty(nameof(Request.Name), out var name) || name.ValueKind != JsonValueKind.String ||
            !message.TryGetProperty(nameof(Request.Arguments), out var args) || args.ValueKind != JsonValueKind.Object)
            throw new JsonException("Expected a tool name and arguments.");
        int seconds = 0;
        bool defer = message.TryGetProperty(nameof(Request.DeferAfterSeconds), out var wait);
        bool probe = message.TryGetProperty(nameof(Request.ImplicitProjectRead), out var implicitRead);
        if (message.EnumerateObject().Count() != (defer || probe ? 3 : 2) ||
            probe && (defer || !name.ValueEquals("get_revit_project_info") || implicitRead.ValueKind != JsonValueKind.True) ||
            defer && (wait.ValueKind != JsonValueKind.Number || !wait.TryGetInt32(out seconds) || seconds is < 1 or > 120))
            throw new JsonException("Invalid request options.");
        return new Request(name.GetString()!, args) { DeferAfterSeconds = seconds, ImplicitProjectRead = probe };
    }

    public static async Task<byte[]> ReadAsync(Stream stream, int limit, CancellationToken cancellation)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellation);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size < 1 || size > limit)
            throw new InvalidDataException($"Invalid pipe frame length {size}. Maximum is {limit} bytes.");
        byte[] bytes = GC.AllocateUninitializedArray<byte>(size);
        await stream.ReadExactlyAsync(bytes, cancellation);
        return bytes;
    }

    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> bytes, int limit, CancellationToken cancellation)
    {
        if (bytes.Length < 1 || bytes.Length > limit)
            throw new InvalidDataException($"Message exceeds {limit} bytes. Reduce the selection or image size.");
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, cancellation);
        await stream.WriteAsync(bytes, cancellation);
        await stream.FlushAsync(cancellation);
    }
}

internal static class Peer
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);

    // PID and image path come from Windows. Neither endpoint accepts a name,
    // PID, user, or trust setting asserted by a message from the other end.
    internal static void CheckServer(NamedPipeClientStream pipe, int expectedPid)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid) || pid != expectedPid)
            throw new UnauthorizedAccessException("The pipe does not belong to the selected Revit process.");
    }

    internal static void CheckClient(NamedPipeServerStream pipe, string expectedExe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid))
            throw new UnauthorizedAccessException("Cannot identify a local client.");
        using var client = Process.GetProcessById(pid);
        using var self = Process.GetCurrentProcess();
        if (client.SessionId != self.SessionId || !string.Equals(client.MainModule?.FileName,
                expectedExe, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Only the installed RevitMCP executable can use this connection.");
    }
}
