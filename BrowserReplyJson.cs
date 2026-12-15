using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Vesper.Engine;
using Vesper.MediaResolver.Models;

namespace VESPER;

internal sealed record BrowserSiteRules(IReadOnlyList<string> NeverCaptureHosts);
internal sealed record BrowserHello(string App, string Handoff, BrowserSiteRules SiteRules, IReadOnlyList<string> Proofs,
    bool ManagedDownloads, string Build,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DeveloperDiagnostics = false);
internal sealed record BrowserPreflight(bool Ready, BrowserSiteRules SiteRules, IReadOnlyList<string> Proofs);
internal sealed record BrowserManagedConnect(bool ManagedDownloads, BrowserSiteRules SiteRules, IReadOnlyList<string> Blocked);
internal sealed record BrowserCommand(string Id, string Action);
internal sealed record BrowserManagedWatch(bool ManagedDownloads, BrowserSiteRules SiteRules, BrowserCommand[]? Commands,
    IReadOnlyList<string> Blocked);
internal sealed record BrowserTransferStatus(string State, bool Accepted);
internal sealed record BrowserCollection(string? Title, string? Provider, bool HasRelatedCollection, string CollectionKind,
    string CollectionUrl, bool CollectionIsDynamic, bool? CollectionIsComplete);
internal sealed record BrowserMediaError(DateTimeOffset? RetryAt, int? Status, string? Resolver, bool FragmentInsteadOfFile);
internal sealed record BrowserOption(int Index, string Label, string Detail, string? Container, bool CanClip, bool ClipUsesWholeFile,
    int? Height = null, bool? HasVideo = null, bool? HasAudio = null, long? SizeBytes = null, bool SizeEstimated = false);
internal sealed record BrowserAudioOutput(string Label, BrowserOption Choice);
internal sealed record BrowserWholeResource(string UrlDigest, long Bytes);
internal sealed record BrowserAudioChoice(string Id, string Label);
internal sealed record BrowserSubtitleChoice(string Language, string Label, bool Auto, string Format, bool EmbedSupported);
internal sealed record BrowserMediaOptionsData(
    string[] PlaybackVideoSamples, string[] PlaybackAudioSamples, int PlaybackMatches, bool PlaybackCatalogueComplete,
    IReadOnlyList<string> PlaybackWitnesses, BrowserWholeResource[]? WholeObjectResources,
    string MediaSession, DateTimeOffset FormatsExpireAt, string DeliveryFingerprint, string[] DeliveryRecipeFingerprints,
    string DeliveryTrackFingerprint, string Title, string Provider, string? MediaId, string? VerifiedPostId,
    double? Duration, bool IsLive, string? Thumbnail, IReadOnlyList<BrowserOption> Choices,
    IReadOnlyList<BrowserOption> OriginalChoices, BrowserOption? AudioM4a, IReadOnlyList<BrowserAudioOutput> AudioOutputs,
    IReadOnlyList<BrowserOption> More, bool HasRelatedCollection, string? CollectionKind, string? CollectionUrl,
    BrowserAudioChoice[] AudioTracks, BrowserSubtitleChoice[] SubtitleOptions, bool? HasMoreUnverifiedFormats = null, bool? SpeculativeMedia = null);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BrowserHello))]
[JsonSerializable(typeof(DownloadEngine.BrowserRefreshStatus))]
[JsonSerializable(typeof(BrowserPreflight))]
[JsonSerializable(typeof(MediaProbeResult))]
[JsonSerializable(typeof(BrowserManagedConnect))]
[JsonSerializable(typeof(BrowserManagedWatch))]
[JsonSerializable(typeof(BrowserTransferStatus))]
[JsonSerializable(typeof(BrowserCollection))]
[JsonSerializable(typeof(BrowserMediaError))]
[JsonSerializable(typeof(BrowserMediaOptionsData))]
internal sealed partial class BrowserReplyJson : JsonSerializerContext
{
    internal static JsonElement Element<T>(T value, JsonTypeInfo<T> typeInfo) => JsonSerializer.SerializeToElement(value, typeInfo);
}

// Fingerprints are NOT wire JSON: retain the original PascalCase, nulls and numeric enums.
internal sealed record BrowserDeliverySubtitle(Uri Url, string Language, string Format);
internal sealed record BrowserDeliveryRecipe(string Url, JobKind Kind, string? MediaPlanJson, MediaOutput Output,
    string? FormatId, string? Quality, string? Referer, string? UserAgent, string? MediaMetadataJson,
    BrowserDeliverySubtitle[]? Subtitles);
internal sealed record BrowserDeliveryTracks(IReadOnlyList<AudioTrack> AudioTracks, IReadOnlyList<SubtitleTrack> Subtitles,
    TimeSpan? Duration, bool IsLive, CollectionHint? Related);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(BrowserDeliveryRecipe))]
[JsonSerializable(typeof(BrowserDeliveryTracks))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class BrowserFingerprintJson : JsonSerializerContext { }