using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Vesper.Engine;

// These shapes include persisted state and hash inputs. Keep property names, order and defaults stable.
[JsonSerializable(typeof(RecoveryManifest.Body), TypeInfoPropertyName = "ManifestBody")]
[JsonSerializable(typeof(RecoveryManifest.Envelope), TypeInfoPropertyName = "ManifestEnvelope")]
[JsonSerializable(typeof(RecoveryManifest.MergeSwapProof), TypeInfoPropertyName = "ManifestSwap")]
[JsonSerializable(typeof(DownloadEngine.RecoveryManifestBody), TypeInfoPropertyName = "CleanupBody")]
[JsonSerializable(typeof(DownloadEngine.RecoveryManifestEnvelope), TypeInfoPropertyName = "CleanupEnvelope")]
[JsonSerializable(typeof(DownloadEngine.MergeSwapProof), TypeInfoPropertyName = "CleanupSwap")]
[JsonSerializable(typeof(HlsTransfer.Cursor), TypeInfoPropertyName = "HlsCursor")]
[JsonSerializable(typeof(HlsWebVttTransfer.Cursor), TypeInfoPropertyName = "WebVttCursor")]
[JsonSerializable(typeof(DashTransfer.Cursor), TypeInfoPropertyName = "DashCursor")]
[JsonSerializable(typeof(SegmentedMergeTransfer.Cursor), TypeInfoPropertyName = "SegmentedMergeCursor")]
[JsonSerializable(typeof(MergeTransfer.Cursor), TypeInfoPropertyName = "MergeCursor")]
[JsonSerializable(typeof(HlsTransportTimeline.CounterState))]
[JsonSerializable(typeof(HlsTransportCodecProfile.TrackProfile[]))]
[JsonSerializable(typeof(BrowserTransferProof))]
[JsonSerializable(typeof(List<BrowserBodyReceiver.JournalEntry>))]
[JsonSerializable(typeof(DownloadListTransfer.JsonList))]
[JsonSerializable(typeof(MediaTimeRange))]
[JsonSerializable(typeof(MediaMergePlan))]
[JsonSerializable(typeof(MediaMergeMetadata))]
[JsonSerializable(typeof(MergeMediaSource))]
[JsonSerializable(typeof(DashDownloadPlan))]
[JsonSerializable(typeof(HlsWebVttPlan))]
[JsonSerializable(typeof(List<HlsSegment>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(DirectMediaPlan.WebmRange))]
[JsonSerializable(typeof(DirectMediaPlan.Mp4Range))]
[JsonSerializable(typeof(PieceMap.Document), TypeInfoPropertyName = "PieceMapDocument")]
[JsonSerializable(typeof(HlsTrackPlan.Document), TypeInfoPropertyName = "HlsTrackDocument")]
[JsonSerializable(typeof(HlsTransfer.PlaylistClip))]
[JsonSerializable(typeof(HlsTransfer.DiscontinuousPlaylistClip))]
[JsonSerializable(typeof(HlsTransfer.PlannedSegment[]))]
[JsonSerializable(typeof(HlsTransfer.MapFingerprint))]
[JsonSerializable(typeof(SegmentedMergeTransfer.HlsShape))]
[JsonSerializable(typeof(SegmentedMergeTransfer.DashShape))]
[JsonSerializable(typeof(SegmentedMergeTransfer.PlaylistFingerprint))]
[JsonSerializable(typeof(ProcessingTiming.TimingRow))]
internal sealed partial class EngineJson : JsonSerializerContext
{
    private static readonly EngineJson Depth8 = new(new JsonSerializerOptions { MaxDepth = 8 });
    private static readonly EngineJson Depth12 = new(new JsonSerializerOptions { MaxDepth = 12 });
    private static readonly EngineJson Depth16 = new(new JsonSerializerOptions { MaxDepth = 16 });
    private static readonly EngineJson Indented = new(new JsonSerializerOptions { WriteIndented = true });

    private JsonTypeInfo<T> Type<T>() => (JsonTypeInfo<T>?)GetTypeInfo(typeof(T))
        ?? throw new NotSupportedException("Missing VESPER JSON metadata for " + typeof(T));

    internal static string Encode<T>(T value) => JsonSerializer.Serialize(value, Default.Type<T>());
    internal static byte[] EncodeBytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Default.Type<T>());
    internal static string EncodeIndented<T>(T value) => JsonSerializer.Serialize(value, Indented.Type<T>());
    internal static void Encode<T>(Stream stream, T value) => JsonSerializer.Serialize(stream, value, Default.Type<T>());

    internal static T? Decode<T>(string json, int depth = 0)
    {
        var context = depth switch { 8 => Depth8, 12 => Depth12, 16 => Depth16, _ => Default };
        return JsonSerializer.Deserialize(json, context.Type<T>());
    }
}
