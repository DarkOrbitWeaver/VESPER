using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Vesper.Engine;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BridgeResponse))]
[JsonSerializable(typeof(MediaProbeResult))]
[JsonSerializable(typeof(SessionCapabilities))]
[JsonSerializable(typeof(BodyReceipt))]
[JsonSerializable(typeof(BodyProgress))]
[JsonSerializable(typeof(DevelopmentTraceWriter.TraceRow))]
[JsonSerializable(typeof(JobStore.StateObservation))]
[JsonSerializable(typeof(DownloadEngine.BrowserObservation))]
[JsonSerializable(typeof(Diagnostics.Acquisitions))]
[JsonSerializable(typeof(HttpTransport.RequestTrace))]
[JsonSerializable(typeof(HttpTransport.ResponseTrace))]
[JsonSerializable(typeof(HttpTransport.ExceptionTrace))]
[JsonSerializable(typeof(HttpTransport.FallbackTrace))]
[JsonSerializable(typeof(HlsTransfer.VariantTrace))]
[JsonSerializable(typeof(HlsTransfer.PlaylistTrace))]
[JsonSerializable(typeof(HlsTransfer.SegmentTrace))]
[JsonSerializable(typeof(HlsTransfer.ValidationTrace))]
[JsonSerializable(typeof(HlsTransfer.InvalidContainerTrace))]
internal sealed partial class BridgeJson : JsonSerializerContext
{
    internal static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Type<T>());

    internal static JsonElement Element(object value) => JsonSerializer.SerializeToElement(value,
        Default.GetTypeInfo(value.GetType()) ?? throw new NotSupportedException("Missing browser JSON metadata for " + value.GetType()));

    internal static string Encode<T>(T value) => JsonSerializer.Serialize(value, Type<T>());

    private static JsonTypeInfo<T> Type<T>() => (JsonTypeInfo<T>?)Default.GetTypeInfo(typeof(T))
        ?? throw new NotSupportedException("Missing browser JSON metadata for " + typeof(T));
}

internal sealed record SessionCapabilities(bool Mux, int MaxInFlight);
internal sealed record BodyReceipt(bool Accepted, Guid JobId, long? Offset, string State);
internal sealed record BodyProgress(long Offset, bool Accepted, Guid? JobId, string? MediaCheck, long? ExpectedPlaybackMs);
