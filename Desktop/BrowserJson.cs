using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Vesper.Engine;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Models;

namespace VESPER;

internal sealed partial class BrowserBridgeHandler
{
    internal sealed record SiteRules(string[] NeverCaptureHosts);
    internal sealed record Hello(string App, string Handoff, SiteRules SiteRules, IReadOnlyList<string> Proofs, bool ManagedDownloads, string Build);
    internal sealed record Preflight(bool Ready, SiteRules SiteRules, IReadOnlyList<string> Proofs);
    internal sealed record ManagedActivity(bool ManagedDownloads, SiteRules SiteRules, BrowserCommand[]? Commands, IReadOnlyList<string> Blocked);
    internal sealed record MediaFailure(DateTimeOffset? RetryAt, int? Status, string? Resolver, bool FragmentInsteadOfFile);
    internal sealed record TransferStatus(string State);
    internal sealed record ResolverObservation(DiscoveryDecision Decision, Guid? RequestId);
    internal sealed record CollectionOffer(string Title, string Provider, bool HasRelatedCollection, string? CollectionKind,
        string? CollectionUrl, bool CollectionIsDynamic, bool? CollectionIsComplete = null);
    internal sealed record AudioOutputOffer(string Label, BrowserOption Choice);
    internal sealed record AudioLabel(string Id, string Label);
    internal sealed record SubtitleLabel(string Language, string Label, bool Auto, string Format, bool EmbedSupported);
    internal sealed record ResourceDigest(string UrlDigest, long Bytes);
    internal sealed record MediaOffer(
        string[] PlaybackVideoSamples, string[] PlaybackAudioSamples, int PlaybackMatches, bool PlaybackCatalogueComplete,
        IReadOnlyList<string> PlaybackWitnesses, ResourceDigest[]? WholeObjectResources, string MediaSession,
        DateTimeOffset FormatsExpireAt, string DeliveryFingerprint, string[] DeliveryRecipeFingerprints, string DeliveryTrackFingerprint,
        string Title, string Provider, string? MediaId, string? VerifiedPostId, double? Duration, bool IsLive, string? Thumbnail,
        IReadOnlyList<BrowserOption> Choices, IReadOnlyList<BrowserOption> OriginalChoices, BrowserOption? AudioM4a,
        IReadOnlyList<AudioOutputOffer> AudioOutputs, IReadOnlyList<BrowserOption> More, bool HasRelatedCollection, string? CollectionKind,
        string? CollectionUrl, IEnumerable<AudioLabel> AudioTracks, IEnumerable<SubtitleLabel> SubtitleOptions);
    internal sealed record SubtitleRecipe(Uri Url, string Language, string Format);
    internal sealed record DeliveryRecipe(string Url, JobKind Kind, string? MediaPlanJson, MediaOutput Output, string? FormatId,
        string? Quality, string? Referer, string? UserAgent, string? MediaMetadataJson, IEnumerable<SubtitleRecipe>? Subtitles);
    internal sealed record TrackRecipe(IReadOnlyList<AudioTrack> AudioTracks, IReadOnlyList<SubtitleTrack> Subtitles, TimeSpan? Duration,
        bool IsLive, CollectionHint? Related);

    [JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(Hello))]
    [JsonSerializable(typeof(Preflight))]
    [JsonSerializable(typeof(ManagedActivity))]
    [JsonSerializable(typeof(MediaFailure))]
    [JsonSerializable(typeof(TransferStatus))]
    [JsonSerializable(typeof(ResolverObservation))]
    [JsonSerializable(typeof(CollectionOffer))]
    [JsonSerializable(typeof(MediaOffer))]
    internal sealed partial class BrowserJson : JsonSerializerContext
    {
        internal static JsonElement Encode<T>(T value) =>
            JsonSerializer.SerializeToElement(value, (JsonTypeInfo<T>)Default.GetTypeInfo(typeof(T))!);
    }

    [JsonSerializable(typeof(DeliveryRecipe))]
    [JsonSerializable(typeof(TrackRecipe))]
    internal sealed partial class RecipeJson : JsonSerializerContext;
}
