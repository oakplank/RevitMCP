using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace RevitMCP;

// There is one in-flight call on each pipe. Closing the pipe cancels queued work
// and discards all trust and preview handles associated with this connection.
internal sealed record Request(string Name, JsonElement Arguments);

internal static class Protocol
{
    public const int RequestLimit = 512 * 1024;
    public const int ReplyLimit = 24 * 1024 * 1024;
    // A client left running during an update must never send a write using
    // the contract of a different add-in release.
    public static string PipeName(int pid) => $"RevitMCP.v1.{Target.Year}.{Target.Version}.{pid}";
    public static object Error(string message) => new { is_error = true, error = message };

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
            !message.TryGetProperty(nameof(Request.Arguments), out var args) || args.ValueKind != JsonValueKind.Object ||
            message.EnumerateObject().Count() != 2)
            throw new JsonException("Expected a tool name and arguments.");
        return new Request(name.GetString()!, args);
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
