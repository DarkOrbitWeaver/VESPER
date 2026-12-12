using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vesper.Engine;

// The existing checkpoint and recovery contract uses default PascalCase serialization.
// Explicit names below preserve the few historical lower-case wrapper properties.
internal sealed record HlsDiscontinuousSegment(string Uri, double Duration, long? RangeLength, long? RangeOffset,
    HlsKey? Key, HlsMap? Map, long Sequence, bool DiscontinuityBefore, long DiscontinuitySequence, bool IsGap);
internal sealed record HlsDiscontinuousClip(HlsDiscontinuousSegment[] Segments, MediaTimeRange Clip);
internal sealed record HlsContinuousClip(List<HlsSegment> Segments, MediaTimeRange Clip);
internal sealed record HlsMapIdentity(string Uri, long? Length, long? Offset, string? KeyUri, byte[]? Iv);
internal sealed record HlsMapShape(long? Length, long? Offset, string? KeyIv);
internal sealed record HlsSegmentShape(long Sequence, double Duration, long? RangeLength, long? RangeOffset,
    bool DiscontinuityBefore, bool IsGap, long DiscontinuitySequence, string? KeyIv, HlsMapShape? Map);
internal sealed record HlsShape(bool IsVod, long MediaSequence, long DiscontinuitySequence, int TargetDuration,
    string? PlaylistType, HlsSegmentShape[] Segments);
internal sealed record DashPartShape(long? Offset, long? Length, double? DurationSeconds, double? StartSeconds);
internal sealed record DashShape(int Version, string RepresentationId, string? Provider, string? MediaId,
    bool RequireAudio, bool RequireVideo, MediaTimeRange? ClipRange, DashPartShape Initialization, DashPartShape[] Fragments);
internal sealed record HlsSourceIdentity(string Base, List<HlsSegment> Segments);
internal sealed record PieceMapData([property: JsonPropertyName("pieceLength")] long PieceLength,
    [property: JsonPropertyName("totalLength")] long TotalLength, [property: JsonPropertyName("sha256")] IReadOnlyList<string> Sha256);
internal sealed record HlsTrackRange(int Version, string Tracks, double StartSeconds, double EndSeconds);
internal sealed record WebmClipData([property: JsonPropertyName("webmClip")] MediaTimeRange WebmClip);
internal sealed record Mp4ClipData([property: JsonPropertyName("mp4Clip")] MediaTimeRange Mp4Clip,
    [property: JsonPropertyName("requireAudio")] bool RequireAudio);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(List<BrowserBodyReceiver.JournalEntry>), TypeInfoPropertyName = "BrowserJournal")]
[JsonSerializable(typeof(BrowserTransferProof))]
[JsonSerializable(typeof(DownloadEngine.MergeSwapProof), TypeInfoPropertyName = "CancelSwapProof")]
[JsonSerializable(typeof(DownloadEngine.RecoveryManifestEnvelope), TypeInfoPropertyName = "CancelManifestEnvelope")]
[JsonSerializable(typeof(DownloadEngine.RecoveryManifestBody), TypeInfoPropertyName = "CancelManifestBody")]
[JsonSerializable(typeof(RecoveryManifest.Body), TypeInfoPropertyName = "RecoveryBody")]
[JsonSerializable(typeof(RecoveryManifest.Envelope), TypeInfoPropertyName = "RecoveryEnvelope")]
[JsonSerializable(typeof(RecoveryManifest.MergeSwapProof), TypeInfoPropertyName = "RecoverySwapProof")]
[JsonSerializable(typeof(HlsTransfer.Cursor), TypeInfoPropertyName = "HlsCursor")]
[JsonSerializable(typeof(HlsWebVttTransfer.Cursor), TypeInfoPropertyName = "WebVttCursor")]
[JsonSerializable(typeof(DashTransfer.Cursor), TypeInfoPropertyName = "DashCursor")]
[JsonSerializable(typeof(MergeTransfer.Cursor), TypeInfoPropertyName = "MergeCursor")]
[JsonSerializable(typeof(SegmentedMergeTransfer.Cursor), TypeInfoPropertyName = "SegmentedCursor")]
[JsonSerializable(typeof(HlsTransportTimeline.CounterState), TypeInfoPropertyName = "HlsCounters")]
[JsonSerializable(typeof(HlsTransportCodecProfile.TrackProfile[]), TypeInfoPropertyName = "HlsTrackProfiles")]
[JsonSerializable(typeof(HlsDiscontinuousSegment[]))]
[JsonSerializable(typeof(List<HlsSegment>), TypeInfoPropertyName = "HlsSegments")]
[JsonSerializable(typeof(HlsDiscontinuousClip))]
[JsonSerializable(typeof(HlsContinuousClip))]
[JsonSerializable(typeof(HlsMapIdentity))]
[JsonSerializable(typeof(HlsShape))]
[JsonSerializable(typeof(DashShape))]
[JsonSerializable(typeof(HlsSourceIdentity))]
[JsonSerializable(typeof(PieceMapData))]
[JsonSerializable(typeof(HlsTrackRange))]
[JsonSerializable(typeof(WebmClipData))]
[JsonSerializable(typeof(Mp4ClipData))]
internal partial class EngineStateJson : JsonSerializerContext
{
    internal static EngineStateJson Read8 { get; } = new(new JsonSerializerOptions { MaxDepth = 8 });
    internal static EngineStateJson Read12 { get; } = new(new JsonSerializerOptions { MaxDepth = 12 });
    internal static EngineStateJson Read16 { get; } = new(new JsonSerializerOptions { MaxDepth = 16 });
}
