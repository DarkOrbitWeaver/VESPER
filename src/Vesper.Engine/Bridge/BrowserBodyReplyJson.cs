using System.Text.Json.Serialization;

namespace Vesper.Engine;

internal sealed record BrowserBodyReceipt(bool Accepted, Guid JobId, long? Offset, string State);
internal sealed record BrowserBodyReply(long Offset, bool Accepted, Guid? JobId, string? MediaCheck,
    long? ExpectedPlaybackMs, int? ChunkBytes);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BrowserBodyReceipt))]
[JsonSerializable(typeof(BrowserBodyReply))]
internal sealed partial class BrowserBodyReplyJson : JsonSerializerContext { }
