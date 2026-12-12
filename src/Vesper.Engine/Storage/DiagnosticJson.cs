using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vesper.Engine;

internal sealed record BrowserDiagnosticDetail(Guid Id, string Extension, string Code, string? Page, string? Resource, JsonElement Facts);
internal sealed record JobDiagnosticDetail(string State, string Kind, string? Host, long CommittedBytes, long? TotalBytes, int RetryCount, string Identity, string Message);
internal sealed record TraceLine(int SchemaVersion, string? Build, Guid SessionId, long Sequence, DateTime ReceivedUtc,
    long ObservationsWrittenBeforeBatch, long? DroppedObservations, bool ObservedBeforeSession, AcquisitionTimelineEvent Observation, bool TrainingEligible);
internal sealed record AcquisitionFailure(string Utc, string? Stage, string? Code, string? FailureClass, Guid? AttemptId);
internal sealed record AcquisitionCase(Guid? CaseId, int Observations, AcquisitionFailure? FirstObservedFailure, Guid?[] LinkedJobs);
internal sealed record InterceptionSummary(int Early, int LateRecovery, int BrowserOnly, int UnresolvedChromeStarts, int OwnershipOverlap);
internal sealed record AcquisitionExport(int SchemaVersion, AcquisitionTimelineEvent[] Events, AcquisitionCase[] Cases, InterceptionSummary Interception);
internal sealed record TimingRow(Guid Job, string Phase, long StartTicks, long EndTicks, long Frequency, double ElapsedMs,
    long Bytes, ulong ProcessReadBytes, ulong ProcessWriteBytes);
internal sealed record HlsVariantTrace(int Variants, int Usable, long Bandwidth, bool ValidAddress, bool SeparateAudio);
internal sealed record HlsPlaylistTrace(int Segments, bool IsVod, long MediaSequence, int TargetDuration, bool Fragmented, bool Encrypted,
    string Unsupported, bool RequireAudio, bool RequireVideo);
internal sealed record HlsSegmentTrace(int Index, long Sequence, int Bytes, long Offset, bool Fragmented, bool Encrypted);
internal sealed record HlsValidationTrace(bool RequireAudio, bool RequireVideo, bool? Audio, bool? Video, long Bytes, int Segments);
internal sealed record HlsInvalidTrace(string Message, long Bytes, bool RequireAudio, bool RequireVideo);
internal sealed record HttpRequestTrace(Guid? RequestId, string Host, int Hop, long? RangeStart, long? RangeEnd, bool Conditional, bool CredentialScope, string Protocol);
internal sealed record HttpResponseTrace(Guid? RequestId, string Host, int Hop, int Status, string Protocol, long? Length, string? Mime,
    long? RangeStart, long? RangeEnd, long? Total, bool Etag, bool Redirected, long ElapsedMs);
internal sealed record HttpExceptionTrace(Guid? RequestId, string Host, int Hop, string Exception, string? Error, long ElapsedMs);
internal sealed record HttpFallbackTrace(string Host, string Exception);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BrowserDiagnosticDetail))]
[JsonSerializable(typeof(JobDiagnosticDetail))]
[JsonSerializable(typeof(TraceLine))]
[JsonSerializable(typeof(AcquisitionExport))]
[JsonSerializable(typeof(TimingRow))]
[JsonSerializable(typeof(HlsVariantTrace))]
[JsonSerializable(typeof(HlsPlaylistTrace))]
[JsonSerializable(typeof(HlsSegmentTrace))]
[JsonSerializable(typeof(HlsValidationTrace))]
[JsonSerializable(typeof(HlsInvalidTrace))]
[JsonSerializable(typeof(HttpRequestTrace))]
[JsonSerializable(typeof(HttpResponseTrace))]
[JsonSerializable(typeof(HttpExceptionTrace))]
[JsonSerializable(typeof(HttpFallbackTrace))]
[JsonSerializable(typeof(JsonElement))]
internal partial class DiagnosticJson : JsonSerializerContext { }
