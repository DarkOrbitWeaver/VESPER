using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Formats;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Protocols;
using Vesper.MediaResolver.Security;
using Vesper.MediaResolver.Utilities;

namespace Vesper.MediaResolver.Discovery;

internal sealed class CandidateOutcome
{
    public List<MediaRepresentation> Representations { get; } = new();
    public List<AudioTrack> AudioTracks { get; } = new();
    public List<SubtitleTrack> Subtitles { get; } = new();
    public TimeSpan? Duration { get; set; }
    public List<MediaError> Problems { get; } = new();
}

/// <summary>
/// Turns unverified candidate URLs (from page markup or from the browser) into verified representations.
/// A direct URL only becomes a representation after a real HEAD/ranged-GET probe returns a success status and a
/// media content type. Manifests go through <see cref="ManifestResolver"/>. Work is capped per page.
/// </summary>
internal sealed class CandidateProcessor
{
    private readonly SecureHttpClient _http;
    private readonly ManifestResolver _manifests;
    private readonly ResolverOptions _o;

    // Enough for a web-optimised MP4's track table. At most this many files are opened per page.
    private const int HeaderBytes = 256 * 1024, MaxHeaderReads = 3;

    public CandidateProcessor(SecureHttpClient http, ManifestResolver manifests, ResolverOptions options)
    {
        _http = http;
        _manifests = manifests;
        _o = options;
    }

    public async Task<CandidateOutcome> ProcessAsync(IEnumerable<MediaCandidate> candidates, MediaRequestContext ctx, CancellationToken ct,
        bool exactAssetGroup = false, double? expectedPlaybackDuration = null, bool collectPlaybackSamples = false)
    {
        var ordered = candidates.DistinctBy(c => c.Url.AbsoluteUri, StringComparer.Ordinal)
            .Take(_o.MaxCandidatesPerPage).ToArray();
        var direct = new DirectProbe?[ordered.Length];
        var manifests = new CandidateOutcome?[ordered.Length];
        int parallelism = Math.Max(1, _o.MaxConcurrentRequests);
        bool DeclaredManifest(int i) => ordered[i].Kind is CandidateKind.Hls or CandidateKind.Dash;
        var directSlots = Enumerable.Range(0, ordered.Length).Where(i => !DeclaredManifest(i)).ToArray();
        // An early slot must fit even if every preceding ambiguous direct
        // turns out to be a manifest. Never speculate beyond the quota.
        var earlySlots = _o.OverlapDeclaredManifests && parallelism > 1 && directSlots.Length > 0
            && !exactAssetGroup && !collectPlaybackSamples && !ordered.Any(c => c.HasRangeEvidence)
            ? Enumerable.Range(0, Math.Min(ordered.Length, Math.Max(0, _o.MaxManifestsPerPage)))
                .Where(DeclaredManifest).Take(Math.Min(2, parallelism - 1)).ToArray()
            : Array.Empty<int>();
        async Task ResolveManifest(int i, CancellationToken token)
        {
            var result = new CandidateOutcome();
            try { await AddManifestAsync(ordered[i].Url, ctx, result, token).ConfigureAwait(false); }
            catch (MediaResolverException ex) { result.Problems.Add(ex.Error); }
            manifests[i] = result;
        }
        using var headerDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerDeadline.CancelAfter(TimeSpan.FromSeconds(ordered.Any(c => c.HasRangeEvidence) ? 12 : 6));
        // Reserve header slots in input order; network completion order must not change the result.
        var headerSlots = ordered.Select((c, i) => (c, i))
            .Where(x => x.c.Kind is not (CandidateKind.Hls or CandidateKind.Dash)
                && (x.c.HasRangeEvidence || UrlUtil.Extension(x.c.Url) is null or "mp4" or "m4v" or "m4a" or "mov" or "webm" or "ogg" or "oga" or "ogv" or "opus"))
            .Take(MaxHeaderReads).Select(x => x.i).ToHashSet();
        await Parallel.ForEachAsync(earlySlots.Concat(directSlots),
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct },
            async (i, token) =>
            {
                if (DeclaredManifest(i))
                {
                    await ResolveManifest(i, token).ConfigureAwait(false);
                    return;
                }
                direct[i] = await ProbeDirectAsync(ordered[i], ctx, exactAssetGroup,
                    headerSlots.Contains(i), headerDeadline.Token, token, expectedPlaybackDuration, collectPlaybackSamples).ConfigureAwait(false);
            }).ConfigureAwait(false);

        var outcome = new CandidateOutcome();
        var manifestSlots = Enumerable.Range(0, ordered.Length)
            .Where(i => ordered[i].Kind is CandidateKind.Hls or CandidateKind.Dash || direct[i]?.Manifest == true)
            .Take(_o.MaxManifestsPerPage).ToArray();
        await Parallel.ForEachAsync(manifestSlots.Where(i => manifests[i] is null),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(2, parallelism)), CancellationToken = ct },
            async (i, token) => await ResolveManifest(i, token).ConfigureAwait(false)).ConfigureAwait(false);

        int manifestIndex = 0;
        int directIndex = 0;
        for (int i = 0; i < ordered.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (manifests[i] is { } manifest)
            {
                int slot = manifestIndex++;
                outcome.Representations.AddRange(manifest.Representations.Select(r =>
                    slot == 0 ? r : r with { Id = $"m{slot}-{r.Id}" }));
                outcome.AudioTracks.AddRange(manifest.AudioTracks);
                outcome.Subtitles.AddRange(manifest.Subtitles);
                outcome.Problems.AddRange(manifest.Problems);
                outcome.Duration ??= manifest.Duration;
            }
            else if (direct[i] is { } result)
            {
                if (result.Problem is not null) outcome.Problems.Add(result.Problem);
                else if (!result.Manifest && result.Probe is { } probe)
                {
                    outcome.Representations.Add(BuildDirect(ordered[i], probe, ctx, directIndex++, result.Facts, result.Mp4LayoutUnverified, result.CompleteDigest, result.PayloadFingerprints));
                    if (result.Facts?.DurationSeconds is { } seconds) outcome.Duration ??= TimeSpan.FromSeconds(seconds);
                }
            }
        }
        return outcome;
    }

    private sealed record DirectProbe(ProbeResult? Probe, DirectMediaFacts? Facts, MediaError? Problem, bool Manifest = false,
        bool Mp4LayoutUnverified = false, string? CompleteDigest = null, IReadOnlyList<string>? PayloadFingerprints = null);

    private async Task<DirectProbe> ProbeDirectAsync(MediaCandidate c, MediaRequestContext ctx,
        bool exactAssetGroup, bool headerSlot, CancellationToken headerToken, CancellationToken ct, double? expectedPlaybackDuration, bool collectPlaybackSamples)
    {
        try
        {
            bool rangedWitness = c.HasRangeEvidence;
            string witnessedMime = c.MimeType?.ToLowerInvariant() ?? "video/mp4";
            bool binaryRange = rangedWitness && witnessedMime is ("application/mp4" or "application/octet-stream" or "binary/octet-stream");
            if (rangedWitness && !binaryRange && witnessedMime is not ("video/mp4" or "audio/mp4" or "audio/m4a" or "audio/x-m4a" or "video/webm" or "audio/webm"))
                return new(null, null, MediaErrors.NoMedia("The observed range uses an unsupported media type.", false));
            byte[]? start = null;
            ProbeResult probe;
            if (rangedWitness && headerSlot && !headerToken.IsCancellationRequested)
            {
                // The bounded prefix range proves the same extent and validator while
                // supplying track metadata, avoiding a redundant one-byte request.
                try { (probe, start) = await _http.ProbeWithStartAsync(c.Url, ctx, HeaderBytes, headerToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { return new(null, null, MediaErrors.NoMedia("The observed file metadata did not arrive in time.", false)); }
            }
            else if (rangedWitness)
                return new(null, null, MediaErrors.NoMedia("The observed file metadata could not be verified within the lookup budget.", false));
            else if (headerSlot && !headerToken.IsCancellationRequested)
            {
                try { (probe, start) = await _http.ProbeWithStartAsync(c.Url, ctx, HeaderBytes, headerToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { probe = await _http.ProbeAsync(c.Url, ctx, ct).ConfigureAwait(false); }
            }
            else probe = await _http.ProbeAsync(c.Url, ctx, ct).ConfigureAwait(false);
            if (probe.InvalidExtent)
            {
                if (rangedWitness || IsMp4(probe, c))
                    return new(null, null, MediaErrors.NoMedia("The server returned an invalid media extent.", false));
                // Malformed range is not evidence of track structure. A separate
                // whole-resource HEAD can still establish an unverified direct file.
                probe = await _http.ProbeAsync(c.Url, ctx, ct).ConfigureAwait(false);
                start = null;
                if (probe.InvalidExtent) return new(null, null, MediaErrors.NoMedia("The server returned an invalid byte range.", false));
            }
            if (!probe.IsSuccess)
                return new(null, null, MediaErrors.FromHttpStatus(probe.StatusCode, c.Url));
            string? completeDigest = null;
            byte[]? completeTail = null;
            Vesper.Shared.Mp4Layout? completeLayout = null;
            IReadOnlyList<string>? completePayload = null;
            if (rangedWitness)
            {
                string? mismatch = probe.StatusCode != 206 ? "range-not-honored"
                    : probe.FinalUrl != c.Url ? "redirected"
                    : !string.Equals(probe.ContentType, witnessedMime, StringComparison.OrdinalIgnoreCase) ? "mime-changed"
                    : probe.ContentLength is not (> 0 and <= MediaCandidate.MaxObservedLength) ? "extent-unavailable"
                    : c.ObservedLength is long exact && probe.ContentLength != exact ? "extent-changed"
                    : c.ObservedMinimumLength is long minimum && probe.ContentLength < minimum ? "extent-too-short"
                    : c.ObservedETag is not null && probe.StrongETag != c.ObservedETag ? "validator-changed" : null;
                if (mismatch is not null)
                {
                    TraceRange(mismatch);
                    return new(null, null, MediaErrors.NoMedia("The observed range no longer identifies the same complete file.", false));
                }
            }
            if (rangedWitness && probe.StrongETag is null)
            {
                // If the prefix already contains a definite video duration, a
                // different program need not consume a whole-object proof.
                // Missing/tail-only metadata and audio siblings remain eligible.
                if (expectedPlaybackDuration is double expected && double.IsFinite(expected)
                    && expected > 0 && start is not null
                    && Mp4HeaderFacts.Read(start, probe.ContentLength) is { HasVideo: true, DurationSeconds: double actual }
                    && actual > 0 && Math.Abs(actual - expected) > Math.Max(2, expected * 0.08))
                {
                    TraceRange("playback-duration-mismatch");
                    return new(null, null, MediaErrors.NoMedia("The media duration differs from the current playback.", false));
                }
                SecureHttpClient.WholeProof? complete = null;
                if (start is not null && !headerToken.IsCancellationRequested)
                {
                    try { complete = await _http.ReadCompleteForProofAsync(c.Url, ctx, probe, start,
                        Mp4HeaderFacts.TailOffset(start, probe.ContentLength!.Value, HeaderBytes), headerToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
                if (complete is null)
                {
                    TraceRange("whole-proof-unavailable");
                    return new(null, null, MediaErrors.NoMedia("The unvalidated range could not be proven as one complete response.", false));
                }
                start = complete.Prefix;
                completeTail = complete.Tail;
                completeDigest = complete.Digest;
                completeLayout = complete.Layout;
                completePayload = complete.PayloadFingerprints;
                TraceRange("whole-proof-verified");
            }
            if (exactAssetGroup && BrowserAssetIdentity.AssetKey(c.Url) != BrowserAssetIdentity.AssetKey(probe.FinalUrl))
                return new(null, null, MediaErrors.Invalid("A source redirected to a different media asset."));

            string ctype = probe.ContentType?.ToLowerInvariant() ?? "";
            if (ctype.Contains("mpegurl") || ctype.Contains("dash+xml"))
                return new(null, null, null, true);
            if (!binaryRange && !IsMedia(probe, c))
                return new(null, null, MediaErrors.NoMedia($"{UrlRedactor.Redact(c.Url)} is not media (content-type '{ctype}')", false));
            DirectMediaFacts? facts = null;
            bool layoutUnverified = false;
            bool binaryMp4 = binaryRange && start is { Length: >= 8 } && start.AsSpan(4,4).SequenceEqual("ftyp"u8);
            bool binaryWebm = binaryRange && witnessedMime != "application/mp4" && start is { Length: >= 4 }
                && start.AsSpan(0,4).SequenceEqual(new byte[] { 0x1a, 0x45, 0xdf, 0xa3 });
            if (binaryRange && !binaryMp4 && !binaryWebm)
                return new(null, null, MediaErrors.NoMedia("The binary range has no recognizable complete media container.", false));
            if (binaryMp4 || !binaryRange && IsMp4(probe, c))
            {
                if (Mp4HeaderFacts.DirectFileProblem(c.Url, probe, start, out layoutUnverified, completeLayout) is { } problem)
                    return new(null, null, problem);
                if (start is not null) facts = await Mp4HeaderFacts.ReadAsync(_http, c.Url, ctx, probe, start,
                    HeaderBytes, headerToken, ct).ConfigureAwait(false);
                if (facts is null && completeTail is not null) facts = Mp4HeaderFacts.ReadTail(completeTail);
                if (Mp4HeaderFacts.SamplesOutsideExtent(facts, probe.ContentLength))
                    return new(null, null, MediaErrors.NoMedia("MP4 sample offsets refer to bytes outside the resource.", true));

            }
            else if (start is not null && (binaryWebm || (CodecInfo.ContainerFromMime(ctype) ?? ExtensionOf(probe, c)) == "webm"))
                facts = WebmHeaderFacts.Read(start, probe.ContentLength);
            else if (start is not null && (CodecInfo.ContainerFromMime(ctype) ?? ExtensionOf(probe, c)) is "ogg" or "oga" or "ogv" or "opus")
                facts = ReadOggAudioFacts(start);
            if (facts is { Encrypted: true })
                return new(null, null, MediaErrors.Drm($"{UrlRedactor.Redact(c.Url)} declares encrypted tracks"));
            // Normalize only after the original response identity and container are checked.
            if (binaryRange && facts is not null)
            {
                witnessedMime = (facts.HasVideo ? "video/" : "audio/") + (binaryWebm ? "webm" : "mp4");
                probe = probe with { ContentType = witnessedMime };
            }
            if (rangedWitness && !CanUseRangedFile(facts, witnessedMime, exactAssetGroup && BrowserAssetIdentity.MetaAsset(c.Url) is not null))
            {
                TraceRange(facts is null ? "track-table-unavailable" : !facts.CompleteFileCandidate ? "incomplete-container"
                    : facts.DurationSeconds is not > 0 ? "duration-unavailable" : "track-or-codec-mismatch");
                return new(null, null, MediaErrors.NoMedia("The ranged source could not be verified as a complete media file.", false));
            }
            IReadOnlyList<string> payload = [];
            if (facts is { CompleteFileCandidate: true, Encrypted: false }
                && (binaryMp4 || IsMp4(probe, c)) && start is not null && probe.ContentLength is long length)
            {
                if (!layoutUnverified) payload = completePayload ?? Mp4HeaderFacts.PayloadFingerprints(start, length);
                // Only explicit playback matching needs extra requests. A stable
                // validator binds all sampled boxes to the same complete resource.
                if (collectPlaybackSamples && probe.StrongETag is not null && payload.Count < 4 && layoutUnverified
                    && start.Length >= 8 && start.AsSpan(4, 4).SequenceEqual("ftyp"u8))
                {
                    var sampled = await SampleStableMp4Async(c.Url, ctx, probe, start, length, headerToken, ct).ConfigureAwait(false);
                    if (sampled is not null)
                    {
                        if (Mp4HeaderFacts.DirectFileProblem(c.Url, probe, start, out layoutUnverified, sampled.Layout) is { } invalid)
                            return new(null, null, invalid);
                        payload = sampled.Samples;
                    }
                }
            }
            return new(probe, facts, null, Mp4LayoutUnverified: layoutUnverified, CompleteDigest: completeDigest,
                PayloadFingerprints: payload);
        }
        catch (MediaResolverException ex) { return new(null, null, ex.Error); }
    }

    private async Task<Mp4HeaderFacts.ProofScanner?> SampleStableMp4Async(Uri url, MediaRequestContext ctx,
        ProbeResult probe, byte[] prefix, long length, CancellationToken budget, CancellationToken ct)
    {
        var scanner = new Mp4HeaderFacts.ProofScanner(length);
        scanner.Append(prefix);
        try
        {
            for (int i = 0; i < 4; i++)
            {
                if (scanner.NextProbeOffset() is not long offset) break;
                if (budget.IsCancellationRequested) return null;
                // Jump over media bodies using only validated top-level sizes.
                // The transport verifies the same URL, strong ETag and extent.
                var next = await _http.ReadBoundedRangeAsync(url, ctx, probe, offset, 16 * 1024, budget).ConfigureAwait(false);
                if (next is null) return null;
                scanner.Append(next);
            }
            scanner.NextProbeOffset();
            return scanner;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (MediaResolverException) { return null; }
    }

    private void TraceRange(string reason)
    {
        if (_o.DevelopmentDecision is not { } observe) return;
        try { observe(new("range-verification", "direct", reason)); }
        catch (Exception) { /* Diagnostics must not change acquisition. */ }
    }

    private static bool CanUseRangedFile(DirectMediaFacts? facts, string mime, bool metaGroup)
    {
        if (facts is not { DurationSeconds: > 0, CompleteFileCandidate: true }
            || facts.HasVideo != mime.StartsWith("video/", StringComparison.Ordinal)
                && !(metaGroup && mime == "video/mp4" && !facts.HasVideo && facts.HasAudio)) return false;
        bool webm = mime.EndsWith("/webm", StringComparison.Ordinal);
        return (!facts.HasVideo || (webm ? facts.VideoCodec is "vp8" or "vp9" or "av1"
                                        : facts.VideoCodec is "h264" or "h265" or "av1"))
            && (!facts.HasAudio || (webm ? facts.AudioCodec is "opus" or "vorbis"
                                        : facts.AudioCodec is "aac" or "mp3"));
    }

    private async Task AddManifestAsync(Uri url, MediaRequestContext ctx, CandidateOutcome outcome, CancellationToken ct)
    {
        var m = await _manifests.ResolveAsync(url, ctx, ct).ConfigureAwait(false);
        outcome.Representations.AddRange(m.Representations);
        outcome.AudioTracks.AddRange(m.AudioTracks);
        outcome.Subtitles.AddRange(m.Subtitles);
        outcome.Duration ??= m.Duration;
    }

    // Some servers label audio-only Ogg as video/ogg. Identify the actual logical streams
    // from the bounded beginning-of-stream pages, never from the extension alone.
    private static DirectMediaFacts? ReadOggAudioFacts(ReadOnlySpan<byte> bytes)
    {
        string? codec = null;
        int streams = 0;
        while (bytes.Length >= 27)
        {
            if (!bytes[..4].SequenceEqual("OggS"u8) || bytes[4] != 0) return null;
            int segments = bytes[26];
            if (bytes.Length < 27 + segments || segments == 0) return null;
            int size = 0;
            foreach (byte length in bytes.Slice(27, segments)) size += length;
            int offset = 27 + segments;
            if (bytes.Length < offset + size) return null;
            if ((bytes[5] & 2) == 0)
                return streams == 1 && codec is not null
                    ? new DirectMediaFacts(false, true, null, null, null, codec, null, false) : null;
            if ((bytes[5] & 1) != 0 || ++streams > 1) return null;
            var body = bytes.Slice(offset, size);
            codec = body.StartsWith("OpusHead"u8) ? "opus"
                : body.Length >= 7 && body[0] == 1 && body[1..].StartsWith("vorbis"u8) ? "vorbis" : null;
            if (codec is null) return null;
            bytes = bytes[(offset + size)..];
        }
        return null;
    }

    private static bool IsMp4(ProbeResult p, MediaCandidate c) =>
        (CodecInfo.ContainerFromMime(p.ContentType?.ToLowerInvariant()) ?? ExtensionOf(p, c)) is "mp4" or "m4v" or "m4a" or "mov";

    private static bool IsMedia(ProbeResult p, MediaCandidate c)
    {
        string ctype = p.ContentType?.ToLowerInvariant() ?? "";
        if (ctype.StartsWith("video/") || ctype.StartsWith("audio/")) return true;
        if (ctype is "application/ogg" or "application/mp4") return true;
        if (ctype is "application/octet-stream" or "binary/octet-stream" or "application/force-download" or "application/x-download" or "")
        {
            string? ext = ExtensionOf(p, c);
            return ext is not null && MediaCandidate.MediaExtensions.Contains(ext);
        }
        return false;
    }

    private static string? ExtensionOf(ProbeResult p, MediaCandidate c)
    {
        string? fromName = p.FileName is null ? null : Path.GetExtension(p.FileName).TrimStart('.').ToLowerInvariant();
        // A download endpoint's .php/.ashx suffix is not the served file's format.
        if (!string.IsNullOrEmpty(fromName) && MediaCandidate.MediaExtensions.Contains(fromName)) return fromName;
        return UrlUtil.Extension(p.FinalUrl) ?? UrlUtil.Extension(c.Url) ?? (string.IsNullOrEmpty(fromName) ? null : fromName);
    }

    private static MediaRepresentation BuildDirect(MediaCandidate c, ProbeResult p, MediaRequestContext ctx, int index, DirectMediaFacts? facts, bool layoutUnverified, string? completeDigest, IReadOnlyList<string>? payloadFingerprints)
    {
        string ctype = p.ContentType?.ToLowerInvariant() ?? "";
        string? ext = ExtensionOf(p, c);
        string? container = CodecInfo.ContainerFromMime(ctype) ?? ext;

        // The file's own track table outranks what its address or content type suggest.
        bool audio = facts is not null ? !facts.HasVideo
            : ctype.StartsWith("audio/")
            || (!ctype.StartsWith("video/") && ext is not null && MediaCandidate.AudioExtensions.Contains(ext))
            || (!ctype.StartsWith("video/") && c.MimeType?.StartsWith("audio/") == true);

        string? resourceHash = null, contentIdentity = completeDigest is null ? null : "sha256-v1:" + completeDigest;
        if (facts is not null && p.StrongETag is { } tag && p.ContentLength is > 0)
        {
            resourceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(p.FinalUrl.AbsoluteUri)));
            contentIdentity = "http-v1:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(resourceHash + "|" + tag + "|" +
                    p.ContentLength.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }

        return new MediaRepresentation
        {
            Id = $"direct-{index}",
            ResourceETag = resourceHash is not null ? p.StrongETag : null,
            BrowserRangeVerified = c.HasRangeEvidence,
            ResourceUrlSha256 = resourceHash,
            ContentIdentity = contentIdentity,
            PlaybackPayloadFingerprints = payloadFingerprints ?? [],
            // An unreadable track table cannot establish equivalent quality.
            // Keep its endpoint distinct instead of discarding a potential file.
            DeliveryId = facts is null ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(c.Url.AbsoluteUri))) : null,
            Url = c.Url,
            Protocol = StreamProtocol.Http,
            Content = audio ? StreamContent.AudioOnly
                : facts is { HasAudio: false } ? StreamContent.VideoOnly : StreamContent.VideoAndAudio,
            // Without a readable track table, whether a video file has sound stays honestly unverified.
            AudioUnverified = !audio && facts is null,
            Mp4LayoutVerified = container is "mp4" or "m4v" or "m4a" or "mov" ? facts is not null && !layoutUnverified : null,
            StandaloneVideo = facts is { HasVideo: true, HasAudio: false, CompleteFileCandidate: true } && (!facts.Fragmented || c.HasRangeEvidence),
            MutedLoop = !audio && c.MutedLoop,
            Container = container,
            Width = facts?.Width ?? c.Width,
            Height = facts?.Height ?? c.Height,
            Hdr = facts?.Hdr ?? HdrKind.Sdr,
            VideoCodec = audio ? null : facts?.VideoCodec,
            AudioCodec = facts is { HasAudio: true } ? facts.AudioCodec : audio && ctype is "audio/mpeg" or "audio/mp3" ? "mp3" : null,
            BitrateKbps = c.Bitrate is { } b ? (int)Math.Min(int.MaxValue, b / 1000) : null,
            FileSize = p.ContentLength,
            ExpiresAt = ExpiryParser.Earliest(c.Url, p.FinalUrl),
            Label = c.Label,
            Context = ctx
        };
    }
}
