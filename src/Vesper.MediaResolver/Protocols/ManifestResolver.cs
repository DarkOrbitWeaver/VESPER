using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Discovery;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Protocols.Dash;
using Vesper.MediaResolver.Protocols.Hls;

namespace Vesper.MediaResolver.Protocols;

/// <summary>
/// Fetches and interprets an HLS or DASH manifest. DRM, SAMPLE-AES, live streams, multi-period DASH and malformed
/// manifests surface as typed <see cref="MediaResolverException"/>s: they never produce a "successful" result.
/// </summary>
public sealed class ManifestResolver
{
    private readonly SecureHttpClient _http;
    private readonly ResolverOptions _o;

    public ManifestResolver(SecureHttpClient http, ResolverOptions options)
    {
        _http = http;
        _o = options;
    }

    public async Task<ManifestResult> ResolveAsync(Uri url, MediaRequestContext ctx, CancellationToken ct)
    {
        var r = (await _http.GetStringAsync(url, ctx, ct, _o.MaxManifestBytes,
            "application/vnd.apple.mpegurl, application/x-mpegURL, application/dash+xml, */*", allowBinaryManifest: true).ConfigureAwait(false)).EnsureSuccess();
        if (!r.IsText)
            throw new MediaResolverException(MediaErrors.UnsupportedManifest($"Manifest URL returned non-text content ({r.ContentType})"));
        return await ResolveTextAsync(r.Content, r.FinalUrl, ctx, ct).ConfigureAwait(false);
    }

    public async Task<ManifestResult> ResolveTextAsync(string text, Uri url, MediaRequestContext ctx, CancellationToken ct)
    {
        if (LooksLikeHls(text))
            return await ResolveHlsAsync(text, url, ctx, ct).ConfigureAwait(false);
        if (text.Contains("<MPD", StringComparison.Ordinal))
            return await ResolveDashAsync(text, url, ctx, ct).ConfigureAwait(false);
        throw new MediaResolverException(MediaErrors.UnsupportedManifest("Content is neither an HLS playlist nor a DASH manifest")
            with { UserMessage = "The site did not send a readable HLS or DASH playlist." });
    }

    private static bool LooksLikeHls(string text)
    {
        var head = text.AsSpan(0, Math.Min(text.Length, 256)).TrimStart('\uFEFF').TrimStart();
        return head.StartsWith("#EXTM3U", StringComparison.Ordinal);
    }

    private async Task<ManifestResult> ResolveHlsAsync(string text, Uri url, MediaRequestContext ctx, CancellationToken ct)
    {
        var parsed = HlsParser.Parse(text, url, _o.MaxSegmentsPerRepresentation * 2);

        if (parsed.Media is { } media)
        {
            GuardMedia(media);
            var result = HlsRepresentationBuilder.FromMedia(media, url, ctx);
            // A bare playlist has no declared track roles. Read only a clear,
            // stable initialization; missing evidence leaves the old uncertainty.
            var facts = await InspectHlsInitializationAsync(media, ctx, ct).ConfigureAwait(false);
            return facts is null ? result : result with { Representations = [WithTrackFacts(result.Representations.Single(), facts)] };
        }

        var master = parsed.Master!;
        if (master.SessionProtection == HlsProtection.Drm)
            throw new MediaResolverException(MediaErrors.Drm("HLS master playlist declares a DRM session key"));
        if (master.SessionProtection == HlsProtection.SampleAes)
            throw new MediaResolverException(MediaErrors.UnsupportedManifest("HLS SAMPLE-AES encryption is not supported"));
        if (master.Variants.Count == 0)
            throw new MediaResolverException(MediaErrors.UnsupportedManifest("HLS master playlist has no variants"));

        // Probe one variant and, if needed, its default audio rendition.
        HlsMediaPlaylist? probe = null;
        HlsMediaPlaylist? audioProbe = null;
        Uri? probedVariant = null;
        Uri? probedAudio = null;
        try
        {
            var variant = SelectProbeVariant(master);
            probe = await ProbeHlsAsync(variant.Url, ctx, ct).ConfigureAwait(false);
            if (probe is not null)
            {
                probedVariant = variant.Url;
                Uri? audio = master.Renditions.Where(r => r.Type == "AUDIO" && r.GroupId == variant.AudioGroup && r.Url is not null)
                    .OrderByDescending(r => r.IsDefault).FirstOrDefault()?.Url;
                if (audio is not null)
                {
                    audioProbe = await ProbeHlsAsync(audio, ctx, ct).ConfigureAwait(false);
                    if (audioProbe is not null) probedAudio = audio;
                }
            }
        }
        catch (MediaResolverException ex) when (ex.Error.Code is MediaErrorCode.NetworkFailure or MediaErrorCode.VideoUnavailable)
        {
            _o.Diagnostics?.Invoke("HLS probe playlist unavailable");
        }

        var built = HlsRepresentationBuilder.FromMaster(master, url, ctx, probe, probedVariant, audioProbe, probedAudio);
        // The master CODECS list is a declaration, not proof of the selected
        // variant's track table. Inspect only the one already-probed variant.
        var trackFacts = probe is null ? null : await InspectHlsInitializationAsync(probe, ctx, ct).ConfigureAwait(false);
        if (trackFacts is null || probedVariant is null) return built;
        // A track table proves the rendition, not the absence of an audio sibling.
        // Mark it standalone only when the master itself declares a single-role
        // variant without an audio group and the probed bytes confirm it.
        var variants = master.Variants.Where(v => v.Url == probedVariant).Take(2).ToArray();
        bool standalone = variants.Length == 1 && variants[0].AudioGroup is null
            && trackFacts.HasVideo && !trackFacts.HasAudio
            && !built.Representations.Any(rep => rep.Url != probedVariant && rep.HasAudio);
        return built with { Representations = built.Representations.Select(rep => rep.Url == probedVariant
            ? WithTrackFacts(rep, trackFacts) with { StandaloneVideo = standalone
                && rep.Content == StreamContent.VideoOnly && rep.VideoCodec is not null && !rep.AudioUnverified }
            : rep).ToArray() };
    }

    private async Task<DirectMediaFacts?> InspectHlsInitializationAsync(HlsMediaPlaylist media, MediaRequestContext ctx, CancellationToken ct)
    {
        if (media.Protection != HlsProtection.None || media.HasDiscontinuities || media.Segments.Count == 0
            || media.Segments[0].Map is not { } map || media.Segments.Any(segment => segment.Map != map || segment.Key is not null)
            || map.Range is { } range && (range.Offset < 0 || range.Length <= 0 || range.Offset > 128 * 1024L - range.Length))
            return null;
        try
        {
            var (probe, bytes) = await _http.ProbeWithStartAsync(map.Url, ctx, 128 * 1024, ct, retryForbidden: false).ConfigureAwait(false);
            if (probe.StatusCode is 401 or 403 or 429 or 451)
                throw new MediaResolverException(MediaErrors.FromHttpStatus(probe.StatusCode, map.Url));
            byte[]? initialization = InitializationWindow(bytes, map.Range);
            if (!probe.IsSuccess || probe.FinalUrl != map.Url || initialization is null || Mp4HeaderFacts.Read(initialization) is not { } facts) return null;
            if (facts.Encrypted) throw new MediaResolverException(MediaErrors.Drm("HLS initialization contains protected tracks"));
            return facts;
        }
        catch (MediaResolverException ex) when (ex.Error.Code is MediaErrorCode.NetworkFailure or MediaErrorCode.VideoUnavailable)
        { return null; }
    }

    internal static byte[]? InitializationWindow(byte[]? prefix, ByteRange? range)
    {
        if (prefix is null || range is not { } r) return prefix;
        return r.Offset >= 0 && r.Length > 0 && r.Offset <= prefix.Length - r.Length
            ? prefix.AsSpan((int)r.Offset, (int)r.Length).ToArray() : null;
    }

    private static MediaRepresentation WithTrackFacts(MediaRepresentation rep, DirectMediaFacts facts)
    {
        StreamContent content = facts.HasVideo ? facts.HasAudio ? StreamContent.VideoAndAudio : StreamContent.VideoOnly : StreamContent.AudioOnly;
        return rep with
        {
            Content = content, AudioUnverified = false,
            Width = facts.HasVideo ? facts.Width ?? rep.Width : null,
            Height = facts.HasVideo ? facts.Height ?? rep.Height : null,
            Hdr = facts.HasVideo ? facts.Hdr ?? rep.Hdr : HdrKind.Sdr,
            VideoCodec = facts.HasVideo ? facts.VideoCodec ?? rep.VideoCodec : null,
            AudioCodec = facts.HasAudio ? facts.AudioCodec ?? rep.AudioCodec : null,
            RawCodecs = content == rep.Content ? rep.RawCodecs : null,
            AudioGroupId = content == StreamContent.VideoOnly ? rep.AudioGroupId : null,
            Container = facts.HasVideo ? "mp4" : "m4a"
        };
    }

    private async Task<HlsMediaPlaylist?> ProbeHlsAsync(Uri url, MediaRequestContext ctx, CancellationToken ct)
    {
        var response = (await _http.GetStringAsync(url, ctx, ct, _o.MaxManifestBytes, allowBinaryManifest: true)
            .ConfigureAwait(false)).EnsureSuccess();
        var media = HlsParser.Parse(response.Content, response.FinalUrl, _o.MaxSegmentsPerRepresentation * 2).Media;
        if (media is not null) GuardMedia(media);
        return media;
    }

    private static HlsVariant SelectProbeVariant(HlsMasterPlaylist master)
    {
        // Keep the liveness probe aligned with the engine's default muxed variant.
        var externalAudioGroups = master.Renditions
            .Where(r => r.Type == "AUDIO" && r.Url is not null)
            .Select(r => r.GroupId)
            .ToHashSet(StringComparer.Ordinal);
        var usable = master.Variants.Where(variant =>
        {
            bool audioOnly = variant.Height is null && variant.Codecs is { } codecs
                && !codecs.Contains("avc", StringComparison.OrdinalIgnoreCase)
                && !codecs.Contains("hvc", StringComparison.OrdinalIgnoreCase)
                && !codecs.Contains("hev", StringComparison.OrdinalIgnoreCase)
                && !codecs.Contains("vp0", StringComparison.OrdinalIgnoreCase)
                && !codecs.Contains("av01", StringComparison.OrdinalIgnoreCase);
            return variant.AudioGroup is null || !externalAudioGroups.Contains(variant.AudioGroup) || audioOnly;
        }).ToList();

        return usable.Count > 0
            ? usable.MaxBy(variant => variant.Bandwidth)!
            : master.Variants[0];
    }

    private static void GuardMedia(HlsMediaPlaylist p)
    {
        if (p.Protection == HlsProtection.Drm)
            throw new MediaResolverException(MediaErrors.Drm("HLS playlist uses a DRM key format"));
        if (p.Protection == HlsProtection.SampleAes)
            throw new MediaResolverException(MediaErrors.UnsupportedManifest("HLS SAMPLE-AES encryption is not supported"));
        if (p.IsLive)
            throw new MediaResolverException(MediaErrors.Live("HLS playlist has no EXT-X-ENDLIST"));
        if (p.HasGaps)
            throw new MediaResolverException(MediaErrors.UnsupportedManifest("HLS playlists with missing segments (EXT-X-GAP) are not supported"));
        if (p.IsIFrameOnly)
            throw new MediaResolverException(MediaErrors.UnsupportedManifest("HLS I-frame-only playlists are not supported"));
    }

    private async Task<ManifestResult> ResolveDashAsync(string text, Uri url, MediaRequestContext ctx, CancellationToken ct)
    {
        var m = DashParser.Parse(text, url, _o.MaxSegmentsPerRepresentation);
        if (m.IsProtected)
            throw new MediaResolverException(MediaErrors.Drm($"DASH ContentProtection present: {string.Join(", ", m.ProtectionSchemes)}"));
        if (m.IsDynamic)
            throw new MediaResolverException(MediaErrors.Live("DASH manifest is dynamic (live)"));
        if (m.Representations.Count == 0)
            throw new MediaResolverException(MediaErrors.UnsupportedManifest(
                "DASH manifest contains no usable representations" + (m.Warnings.Count > 0 ? $" ({m.Warnings[0]})" : "")));
        var result = DashRepresentationBuilder.Build(m, url, ctx);
        if (m.Representations is not [var declaration] || result.Representations is not [var rep]
            || declaration.ProgressiveUrl is not { } source || rep.Protocol != StreamProtocol.Http
            || declaration.EvidenceInitRange is not { } init || declaration.EvidenceIndexRange is not { } index
            || init.Offset != 0 || init.Length <= 0 || index.Offset != init.Length
            || index.Length is < 32 or > DashIndexEvidence.MaxIndexBytes) return result;
        using var evidenceBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        evidenceBudget.CancelAfter(TimeSpan.FromMilliseconds(1200));
        try
        {
            var probe = await _http.ProbeAsync(source, ctx, evidenceBudget.Token).ConfigureAwait(false);
            if (!probe.IsSuccess || probe.FinalUrl != source || probe.StrongETag is null
                || probe.ContentLength is not long length || index.Offset > length - index.Length) return result;
            var bytes = await _http.ReadBoundedRangeAsync(source, ctx, probe, index.Offset, (int)index.Length, evidenceBudget.Token).ConfigureAwait(false);
            if (bytes is null) return result;
            var evidence = DashIndexEvidence.Parse(source, init, index, bytes, length, _o.MaxSegmentsPerRepresentation);
            if (evidence is not null) return result with { Representations = [rep with { PlaybackIndexEvidence = evidence }] };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* Optional evidence budget expired. */ }
        catch (MediaResolverException) { ct.ThrowIfCancellationRequested(); /* Optional evidence unavailable. */ }
        return result;
    }
}
