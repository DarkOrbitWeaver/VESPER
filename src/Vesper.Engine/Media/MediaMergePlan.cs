using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vesper.Engine;

/// <summary>
/// One source track of a merge job: a single HTTP object of exactly known size, fetched with bounded range requests.
/// <see cref="Identity"/> is provider evidence that identifies the exact encoded bytes (for YouTube: itag, last-modified
/// and content length). It is what allows a refreshed signed URL to continue committed bytes; titles or video ids never do.
/// </summary>
public sealed record MergeTrack(string Role, string FormatId, string Url, long Size, string Container,
    string? Codec = null, string? Identity = null, string? Language = null, MergeMediaSource? Source = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResourceETag = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ResourceUrlSha256 = null);

public sealed record MergeSubtitle(string Url, string Format, string Language, string? Name = null);

/// <summary>Plan for a segmented rendition. HLS resolves a static playlist at run time; DASH has explicit fMP4 parts.</summary>
public sealed record MergeMediaSource(string Protocol, string? PlaylistUrl = null, DashDownloadPlan? Dash = null);

public sealed record MediaMergeChapter(string Title, TimeSpan Start, TimeSpan? End = null);

public sealed record MediaMergeMetadata
{
    public string? Title { get; init; }
    public string? Uploader { get; init; }
    public string? Description { get; init; }
    public string? Artist { get; init; }
    public string? Album { get; init; }
    public string? AlbumArtist { get; init; }
    public int? TrackNumber { get; init; }
    public int? DiscNumber { get; init; }
    public string? ReleaseDate { get; init; }
    public TimeSpan? Duration { get; init; }
    // Non-init JSON setter preserves the default for omitted legacy members under source generation.
    [JsonInclude]
    public IReadOnlyList<MediaMergeChapter> Chapters { get; internal set; } = [];
}

/// <summary>
/// Immutable plan for a native remux job (separate video + audio, or a single track normalised into a clean container).
/// Contains no cookies, authorization headers or keys.
/// </summary>
public sealed record MediaMergePlan
{
    public const long MaxTrackBytes = 256L * 1024 * 1024 * 1024;
    private static readonly string[] Outputs = ["mp4", "m4a", "webm", "mkv"];

    [JsonInclude]
    public int Version { get; internal set; } = 1;
    public string? Provider { get; init; }
    public string? MediaId { get; init; }
    public required string OutputContainer { get; init; }
    public required IReadOnlyList<MergeTrack> Tracks { get; init; }
    [JsonInclude]
    public bool RequireAudio { get; internal set; } = true;
    public bool RequireVideo { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ExpectedPlaybackMs { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MediaMergeMetadata? Metadata { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MediaTimeRange? ClipRange { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MediaTimeRange? OutputRange { get; init; }
    [JsonInclude]
    public IReadOnlyList<MergeSubtitle> Subtitles { get; internal set; } = [];

    public string ToJson() => JsonSerializer.Serialize(this, MediaPlanJson.Default.MediaMergePlan);
    public long TotalBytes => Tracks.Where(t => t.Source is null).Sum(t => t.Size);

    internal bool IsSegmented => Tracks.Any(track => track.Source is not null);
    [JsonIgnore]
    public bool CanClipLocalMp4 => OutputRange is null && Subtitles is { Count: 0 }
        && (OutputContainer == "mp4" && RequireVideo
            && (RequireAudio && (Tracks is [var single] && IsClipVideo(single, "muxed")
                || Tracks is { Count: 2 } && Tracks.Any(track => IsClipVideo(track, "video"))
                && Tracks.Any(IsClipAudio))
                || !RequireAudio && Tracks is [var video] && IsClipVideo(video, "video"))
            || OutputContainer == "m4a" && RequireAudio && !RequireVideo
                && Tracks is [var audio] && IsClipAudio(audio));

    private static bool IsClipVideo(MergeTrack? track, string role) => track is
        { Source: null, Container: "mp4", Codec: "h264" or "h265" or "av1" or "vp9", Identity.Length: > 0, Size: > 0 and <= MaxTrackBytes } && track.Role == role;

    private static bool IsClipAudio(MergeTrack? track) => track is
        { Role: "audio", Source: null, Container: "mp4" or "m4a", Codec: "aac", Identity.Length: > 0, Size: > 0 and <= MaxTrackBytes };

    internal long OffsetOf(int index)
    {
        long offset = 0;
        for (int i = 0; i < index; i++) offset += Tracks[i].Size;
        return offset;
    }

    /// <summary>
    /// Direct-file URLs are excluded so signed links can rotate. Segmented source URLs stay in the fingerprint
    /// because their cursor is bound to the exact playlist or fragment map.
    /// </summary>
    internal string Fingerprint
    {
        get
        {
            var sb = new StringBuilder();
            sb.Append(Version).Append('|').Append(Provider).Append('|').Append(MediaId).Append('|').Append(OutputContainer)
              .Append('|').Append(RequireAudio).Append('|').Append(RequireVideo);
            if (ExpectedPlaybackMs is long expected) sb.Append("|P:").Append(expected);
            if (OutputRange is not null) sb.Append("|O:").Append(JsonSerializer.Serialize(OutputRange, MediaTimeRangeJsonContext.Default.MediaTimeRange));
            if (ClipRange is not null) sb.Append("|C:").Append(JsonSerializer.Serialize(ClipRange, MediaTimeRangeJsonContext.Default.MediaTimeRange));
            foreach (var t in Tracks)
            {
                sb.Append("|T:").Append(t.Role).Append(',').Append(t.FormatId).Append(',').Append(t.Size).Append(',')
                  .Append(t.Container).Append(',').Append(t.Codec).Append(',').Append(t.Identity).Append(',').Append(t.Language);
                if (t.ResourceETag is not null)
                    sb.Append(",R:").Append(t.ResourceUrlSha256).Append(',')
                        .Append(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(t.ResourceETag))));
                if (t.Source is not null)
                    sb.Append(",S:").Append(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(t.Source, MediaPlanJson.Default.MergeMediaSource)))));
            }
            foreach (MergeSubtitle subtitle in Subtitles)
            {
                if (!Uri.TryCreate(subtitle.Url, UriKind.Absolute, out Uri? uri)) continue;
                // Preserve the existing subtitle fingerprint; the query is hashed separately below.
                sb.Append("|S:").Append(HttpTransport.LegacyResourceIdentity(uri)).Append(',')
                    .Append(JsonSerializer.Serialize(new[] { subtitle.Format, subtitle.Language, subtitle.Name ?? "" }, MediaPlanJson.Default.StringArray))
                    .Append(',').Append(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.Query))));
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        }
    }

    /// <summary>True only when every track carries byte identity and the replacement describes the same bytes.</summary>
    internal bool CanContinueWith(MediaMergePlan replacement, out string why)
    {
        if (Tracks.Any(t => string.IsNullOrEmpty(t.Identity)))
        {
            why = IsSegmented || replacement.IsSegmented
                ? "The selected HLS/DASH tracks have no byte-level identity for every rendition. Saved segments were kept; open the source page and add a new download."
                : "The original plan has no byte-level identity for every track, so saved data cannot be continued from a new link.";
            return false;
        }
        if (replacement.Fingerprint != Fingerprint)
        {
            why = IsSegmented || replacement.IsSegmented
                ? "The HLS playlist or DASH fragment map changed. Saved segments were kept because VESPER cannot yet verify the refreshed parts against them; open the source page and add a new download."
                : "The newly resolved representation differs (format, size or encoding identity). Saved data was kept; restart as a separate copy.";
            return false;
        }
        why = "";
        return true;
    }

    internal static bool TryParse(string? json, bool allowPrivate, out MediaMergePlan plan, out string error)
    {
        plan = null!;
        error = "The media merge plan is missing or invalid. Resolve the source again; saved data was kept.";
        if (json is null || json.Length > 24 * 1024 * 1024) return false;
        try
        {
            var value = JsonSerializer.Deserialize(json, MediaPlanJson.Read12.MediaMergePlan);
            if (value is null || value.Version is not (1 or 2 or 3) || !Outputs.Contains(value.OutputContainer)
                || value.Tracks is not { Count: >= 1 and <= 4 }
                || value.Subtitles is not { Count: <= 25 }
                || (value.Provider?.Length ?? 0) > 80 || (value.MediaId?.Length ?? 0) > 256) return false;
            if (value.Metadata is { } metadata && !ValidMetadata(metadata)) return false;
            bool segmented = value.Tracks.Any(track => track?.Source is not null);
            if (value.ExpectedPlaybackMs is not null && (value.ExpectedPlaybackMs is < 1 or > 604800000
                || value.Provider != "browser" || segmented || value.ClipRange is not null || value.OutputRange is not null
                || value.Subtitles.Count != 0)) return false;
            bool muxed = value.Tracks.Any(track => track?.Role == "muxed");
            int expectedVersion = segmented ? 2 : value.Subtitles.Count > 0 || muxed ? 3 : 1;
            if (value.Version != expectedVersion) return false;
            if (value.OutputRange is { IsValid: false }) return false;
            if (value.ClipRange is { IsValid: false }) return false;
            if (segmented && value.Tracks.Any(track => track?.Source is null)) return false;
            int videos = 0, audios = 0, muxedTracks = 0;
            foreach (var t in value.Tracks)
            {
                if (t is null || t.Role is not ("video" or "audio" or "muxed") || t.FormatId is not { Length: > 0 and <= 256 }
                    || (t.Source is null ? t.Size <= 0 || t.Size > MaxTrackBytes : t.Size != 0)
                    || t.Container is not ("mp4" or "m4a" or "webm" or "ts")
                    || (t.Identity?.Length ?? 0) > 512 || (t.Codec?.Length ?? 0) > 64 || (t.Language?.Length ?? 0) > 35
                    || t.Url is not { Length: > 0 and <= 16384 } || !UrlPolicy.TryParse(t.Url, out var uri, out _)) return false;
                UrlPolicy.EnsureAllowed(uri, allowPrivate);
                if (t.Identity?.StartsWith("sha256-v1:", StringComparison.Ordinal) == true
                    && (t.Source is not null || t.ResourceETag is not null || t.ResourceUrlSha256 is not null
                        || t.Identity.Length != 74 || !t.Identity[10..].All(Uri.IsHexDigit))) return false;
                if ((t.ResourceETag is null) != (t.ResourceUrlSha256 is null)) return false;
                if (t.ResourceETag is { } resourceTag)
                {
                    if (t.Source is not null || resourceTag.Length > 256
                        || !System.Net.Http.Headers.EntityTagHeaderValue.TryParse(resourceTag, out var tag)
                        || tag.IsWeak || tag.Tag == "*" || t.ResourceUrlSha256 is not { Length: 64 } hash
                        || !hash.All(Uri.IsHexDigit)) return false;
                    string identity = "http-v1:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                        hash + "|" + resourceTag + "|" + t.Size.ToString(System.Globalization.CultureInfo.InvariantCulture))));
                    if (t.Identity != identity) return false;
                }
                if (t.Source is { } source && !ValidSource(t, source, allowPrivate)) return false;
                if (t.Role == "video") videos++;
                else if (t.Role == "audio") audios++;
                else { muxedTracks++; videos++; audios++; }
            }
            if (muxedTracks > 0 && (muxedTracks != 1 || value.Tracks.Count != 1 || segmented)) return false;
            if (videos > 1 || (value.RequireVideo && videos == 0) || (value.RequireAudio && audios == 0)) return false;
            if (segmented && (videos != 1 || audios != 1 || !value.RequireVideo || !value.RequireAudio
                || value.Tracks.Select(t => t.Source!.Protocol).Distinct(StringComparer.Ordinal).Count() != 1)) return false;
            if (value.OutputContainer == "m4a" && videos > 0) return false;
            if (value.ClipRange is not null)
            {
                if (!segmented && !value.CanClipLocalMp4) return false;
                if (value.Tracks.Any(track => track.Source?.Dash?.Fragments.Any(fragment => fragment.DurationSeconds is null) == true))
                    return false;
            }
            if (value.Subtitles.Count > 0)
            {
                if (value.OutputContainer is not ("mkv" or "mp4") || segmented || value.ClipRange is not null
                    || value.OutputRange is not null || !value.RequireVideo)
                    return false;
                foreach (MergeSubtitle? subtitle in value.Subtitles)
                {
                    if (subtitle is null || subtitle.Format is not ("srt" or "vtt")
                        || !ValidSubtitleLanguage(subtitle.Language)
                        || (subtitle.Name?.Length ?? 0) > 128
                        || subtitle.Name?.Any(char.IsControl) == true
                        || subtitle.Url is not { Length: > 0 and <= 16384 }
                        || !UrlPolicy.TryParse(subtitle.Url, out Uri subtitleUri, out _)) return false;
                    UrlPolicy.EnsureAllowed(subtitleUri, allowPrivate);
                }
            }
            plan = value;
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or BlockedAddressException or NotSupportedException) { return false; }
    }

    internal static bool TryParseMetadata(string? json, out MediaMergeMetadata? metadata)
    {
        metadata = null;
        if (json is not { Length: > 0 and <= 16_384 }) return false;
        try
        {
            MediaMergeMetadata? value = JsonSerializer.Deserialize(json, MediaPlanJson.Read8.MediaMergeMetadata);
            if (value is null || !ValidMetadata(value)) return false;
            metadata = value;
            return true;
        }
        catch (JsonException) { return false; }
    }

    internal static bool HasAudioTagValues(MediaMergeMetadata metadata) =>
        metadata.Title is { Length: > 0 } || metadata.Artist is { Length: > 0 } || metadata.Album is { Length: > 0 }
        || metadata.AlbumArtist is { Length: > 0 } || metadata.TrackNumber is not null || metadata.DiscNumber is not null
        || metadata.ReleaseDate is { Length: > 0 };

    internal static bool SupportsAudioMetadataFile(string? fileName) =>
        Path.GetExtension(fileName)?.ToLowerInvariant() is ".mp3" or ".flac" or ".ogg" or ".opus";

    private static bool ValidSource(MergeTrack track, MergeMediaSource source, bool allowPrivate)
    {
        if (source.Protocol == "hls")
        {
            if (source.PlaylistUrl is not { Length: > 0 and <= 16384 } playlist || source.Dash is not null
                || !string.Equals(playlist, track.Url, StringComparison.Ordinal)
                || !UrlPolicy.TryParse(playlist, out var uri, out _)) return false;
            UrlPolicy.EnsureAllowed(uri, allowPrivate);
            return track.Container is "mp4" or "m4a" or "ts";
        }
        if (source.Protocol != "dash" || source.PlaylistUrl is not null || source.Dash is not { } dash
            || track.Container is not ("mp4" or "m4a")
            || dash.RepresentationId != track.FormatId
            || dash.RequireAudio != (track.Role == "audio")
            || dash.RequireVideo != (track.Role == "video")) return false;
        return DashDownloadPlan.TryParse(dash.ToJson(), allowPrivate, out _, out _);
    }

    internal static bool ValidMetadata(MediaMergeMetadata metadata)
    {
        if ((metadata.Title?.Length ?? 0) > 512 || (metadata.Uploader?.Length ?? 0) > 256
            || (metadata.Description?.Length ?? 0) > 8192 || metadata.Chapters is not { Count: <= 200 }
            || (metadata.Artist?.Length ?? 0) > 256 || (metadata.Album?.Length ?? 0) > 512
            || (metadata.AlbumArtist?.Length ?? 0) > 256
            || metadata.TrackNumber is < 1 or > 999 || metadata.DiscNumber is < 1 or > 999
            || !ValidReleaseDate(metadata.ReleaseDate)
            || metadata.Duration is { } duration && (duration <= TimeSpan.Zero || duration > TimeSpan.FromDays(365))) return false;
        TimeSpan previousStart = TimeSpan.MinValue;
        TimeSpan? previousEnd = null;
        foreach (MediaMergeChapter? chapter in metadata.Chapters)
        {
            if (chapter is null || string.IsNullOrWhiteSpace(chapter.Title) || chapter.Title.Length > 256
                || chapter.Start < TimeSpan.Zero || chapter.Start > TimeSpan.FromDays(365) || chapter.Start <= previousStart
                || metadata.Duration is { } mediaDuration && chapter.Start >= mediaDuration
                || chapter.End is { } end && (end <= chapter.Start || end > TimeSpan.FromDays(365)
                    || metadata.Duration is { } boundedDuration && end > boundedDuration)) return false;
            if (previousEnd is { } prior && chapter.Start < prior) return false;
            previousStart = chapter.Start;
            previousEnd = chapter.End;
        }
        return true;
    }

    private static bool ValidReleaseDate(string? value) => value is null
        || value.Length <= 10 && (DateOnly.TryParseExact(value, "yyyy", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _)
            || DateOnly.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _));

    private static bool ValidSubtitleLanguage(string? value)
    {
        if (value is not { Length: >= 2 and <= 35 }) return false;
        string[] parts = value.Split('-');
        if (parts.Length == 0 || parts[0].Length is < 2 or > 3 || parts[0].Any(c => !char.IsAsciiLetter(c))) return false;
        return parts.Skip(1).All(part => part.Length is >= 1 and <= 8 && part.All(char.IsAsciiLetterOrDigit));
    }
}