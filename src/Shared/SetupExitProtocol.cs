using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vesper.Shared;

public static class SetupExitProtocol
{
    public const int Version = 2;
    public const int MaxMessageBytes = 1024 * 1024;
    public const string RequestType = "setup-exit";

    public static string PipeNameForCurrentUser() => WindowsObjectNames.NameForCurrentUser("vesper");

    public static async Task<bool> RequestExitAsync(TimeSpan connectTimeout, TimeSpan replyTimeout, CancellationToken ct)
        => await RequestExitAsync(PipeNameForCurrentUser(), connectTimeout, replyTimeout, ct).ConfigureAwait(false);

    public static async Task<bool> RequestExitAsync(string pipeName, TimeSpan connectTimeout, TimeSpan replyTimeout, CancellationToken ct)
    {
        bool? accepted = await RequestExitAsync(pipeName, connectTimeout, replyTimeout, Version, ct).ConfigureAwait(false);
        accepted ??= await RequestExitAsync(pipeName, connectTimeout, replyTimeout, 1, ct).ConfigureAwait(false);
        return accepted ?? throw new InvalidDataException("VESPER returned an invalid setup shutdown response.");
    }

    private static async Task<bool?> RequestExitAsync(string pipeName, TimeSpan connectTimeout, TimeSpan replyTimeout,
        int version, CancellationToken ct)
    {
        string id = Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connect.CancelAfter(connectTimeout);
            try { await pipe.ConnectAsync(connect.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("VESPER did not answer the setup shutdown request.");
            }
        }

        using var reply = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reply.CancelAfter(replyTimeout);
        await WriteFrameAsync(pipe, CreateRequest(id, version), reply.Token).ConfigureAwait(false);
        string? response = await ReadFrameAsync(pipe, reply.Token).ConfigureAwait(false);
        return response is not null && TryReadResponse(response, id, out bool accepted) ? accepted : null;
    }

    public static bool TryReadRequest(string json, out string id)
    {
        id = "";
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3
                || !root.TryGetProperty("v", out JsonElement version) || version.ValueKind != JsonValueKind.Number
                || (!version.TryGetInt32(out int number) || number is not (1 or Version)) || !root.TryGetProperty("id", out JsonElement requestId)
                || requestId.ValueKind != JsonValueKind.String || !IsRequestId(requestId.GetString())
                || !root.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.String
                || type.GetString() != RequestType)
                return false;
            id = requestId.GetString()!;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    public static string CreateRequest(string id) => CreateRequest(id, Version);

    private static string CreateRequest(string id, int version) =>
        JsonSerializer.Serialize(new SetupExitRequest(version, id, RequestType), SetupExitJsonContext.Default.SetupExitRequest);

    public static string CreateResponse(string id, bool accepted) => JsonSerializer.Serialize(new SetupExitResponse(Version, id, accepted), SetupExitJsonContext.Default.SetupExitResponse);

    public static bool TryReadResponse(string json, string expectedId, out bool accepted)
    {
        accepted = false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 3
                || !root.TryGetProperty("v", out JsonElement version) || version.ValueKind != JsonValueKind.Number
                || (!version.TryGetInt32(out int number) || number is not (1 or Version)) || !root.TryGetProperty("id", out JsonElement requestId)
                || requestId.ValueKind != JsonValueKind.String || requestId.GetString() != expectedId
                || !root.TryGetProperty("accepted", out JsonElement decision)
                || decision.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return false;
            accepted = decision.GetBoolean();
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    internal static Task<string?> ReadFrameAsync(Stream stream, CancellationToken ct) => ReadFrameCoreAsync(stream, ct);

    internal static async Task WriteFrameAsync(Stream stream, string json, CancellationToken ct)
    {
        int length = Encoding.UTF8.GetByteCount(json);
        if (length is <= 0 or > MaxMessageBytes) throw new InvalidDataException("Message size is not allowed.");
        byte[] frame = ArrayPool<byte>.Shared.Rent(length + sizeof(int));
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(frame, length);
            Encoding.UTF8.GetBytes(json.AsSpan(), frame.AsSpan(sizeof(int), length));
            await stream.WriteAsync(frame.AsMemory(0, length + sizeof(int)), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally { ArrayPool<byte>.Shared.Return(frame, clearArray: true); }
    }

    private static async Task<string?> ReadFrameCoreAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[sizeof(int)];
        int headerBytes = await ReadExactAsync(stream, header, allowCleanEnd: true, ct).ConfigureAwait(false);
        if (headerBytes == 0) return null;
        if (headerBytes != header.Length) throw new InvalidDataException("Truncated message header.");

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxMessageBytes) throw new InvalidDataException("Message size is not allowed.");
        byte[] body = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            if (await ReadExactAsync(stream, body.AsMemory(0, length), allowCleanEnd: false, ct).ConfigureAwait(false) != length)
                throw new InvalidDataException("Truncated message body.");
            return Encoding.UTF8.GetString(body, 0, length);
        }
        finally { ArrayPool<byte>.Shared.Return(body, clearArray: true); }
    }

    private static async Task<int> ReadExactAsync(Stream stream, Memory<byte> buffer, bool allowCleanEnd, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[total..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (allowCleanEnd && total == 0) return 0;
                return total;
            }
            total += read;
        }
        return total;
    }

    private static bool IsRequestId(string? id) =>
        id is { Length: >= 8 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}

// Keep the existing wire property names and ordering in all linked projects.
internal sealed record SetupExitRequest(int v, string id, string type);
internal sealed record SetupExitResponse(int v, string id, bool accepted);
[JsonSerializable(typeof(SetupExitRequest))]
[JsonSerializable(typeof(SetupExitResponse))]
internal partial class SetupExitJsonContext : JsonSerializerContext { }
