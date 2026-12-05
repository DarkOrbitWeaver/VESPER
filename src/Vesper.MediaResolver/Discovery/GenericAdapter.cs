using Vesper.Intelligence;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Utilities;

namespace Vesper.MediaResolver.Discovery;

/// <summary>
/// Fallback for everything without a dedicated adapter, and the engine behind browser-assisted discovery:
/// direct files, HLS/DASH URLs, HTML5 media, page metadata, JSON-LD and supported embeds.
/// Nothing is reported as downloadable unless a probe or a manifest parse verified it.
/// </summary>
internal sealed class GenericAdapter : IMediaSourceAdapter
{
    public static readonly AdapterDescriptor Descriptor = new(
        "generic",
        "Generic media (direct files, HTML5, HLS and DASH)",
        _ => true,
        svc => new GenericAdapter(svc),
        new AdapterCapabilities(
            Domains: ["*"],
            UrlPatterns:
            [
                "Direct media files (mp4, webm, mkv, mov, mp3, m4a, ogg, opus, flac, wav ...) verified by HEAD/ranged GET",
                "HLS (.m3u8) and DASH (.mpd) manifest URLs",
                "HTML pages: video/audio/source/track, og:video, twitter:player:stream, JSON-LD VideoObject, inline manifest URLs",
                "Embedded players that a dedicated adapter supports (one level deep)",
                "Browser-supplied candidates (mode B)"
            ],
            SingleItem: true, Playlist: true, AudioOnly: true, Subtitles: true,
            Authentication: "Only via validated browser authorization context (same origin, explicit consent)",
            KnownUnsupported: ["DRM streams", "live streams", "media created by running page scripts", "multi-period DASH"],
            Notes: "Success requires a verified, actionable representation."));

    private const string PageAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.5";

    private readonly ResolverServices _svc;

    public GenericAdapter(ResolverServices svc) => _svc = svc;

    public bool CanHandle(Uri url) => true;

    public Task<MediaDiscoveryResult> ResolveAsync(MediaDiscoveryRequest request, CancellationToken ct) =>
        ResolveAsync(request, null, ct);

    internal async Task<MediaDiscoveryResult> ResolveAsync(MediaDiscoveryRequest request,
        IEnumerable<MediaCandidate>? additionalCandidates, CancellationToken ct, bool includeBrowserCandidates = true, string? requiredProgram = null,
        MediaRequestContext? candidateContext = null)
    {
        var browser = request.ValidatedBrowser;
        if (requiredProgram is not null && (request.PageResponse is not { IsText: true } page
            || !string.Equals(page.FinalUrl.GetLeftPart(UriPartial.Authority), request.Url.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
            || PlayerConfigDiscovery.ExactProgramId(page.FinalUrl) != requiredProgram))
            return MediaDiscoveryResult.Failure(MediaErrors.SourceChanged("The exact post response could not be established."));
        var candidates = new List<MediaCandidate>();
        // An adapter-supplied exact record owns its candidate set; page-wide
        // discovery may supply metadata but must not add competing videos.
        bool exactAdapterRecord = !includeBrowserCandidates && requiredProgram is null && additionalCandidates is not null;
        if (requiredProgram is null && includeBrowserCandidates && browser is not null) candidates.AddRange(browser.Candidates);

        PageMetadata? meta = null;
        Uri pageUrl = request.Url;

        if (exactAdapterRecord)
        {
            // An exact adapter already resolved the requested media. Do not
            // refetch a potentially login-gated page or admit its other players.
            candidates.AddRange(additionalCandidates!);
            if (request.PageResponse is { IsText: true } loaded
                && loaded.FinalUrl.GetLeftPart(UriPartial.Authority) == request.Url.GetLeftPart(UriPartial.Authority))
            {
                pageUrl = loaded.FinalUrl;
                meta = PageScanner.Scan(loaded.Content, loaded.FinalUrl, _svc.Options.MaxCandidatesPerPage);
            }
        }
        else if (candidates.Count == 0)
        {
            var kind = MediaCandidate.Classify(pageUrl, null);
            if (requiredProgram is null && kind != CandidateKind.Unknown)
            {
                candidates.Add(new MediaCandidate(pageUrl, kind));
            }
            else
            {
                var resp = (request.PageResponse ?? await _svc.Http.GetStringAsync(pageUrl, request.AuthContext, ct, accept: PageAccept).ConfigureAwait(false)).EnsureSuccess();
                request.PageResponse = resp;
                pageUrl = resp.FinalUrl;

                if (!resp.IsText)
                {
                    var k = MediaCandidate.Classify(resp.FinalUrl, resp.ContentType);
                    candidates.Add(new MediaCandidate(resp.FinalUrl, k == CandidateKind.Unknown ? CandidateKind.Direct : k, resp.ContentType));
                }
                else if (requiredProgram is null && SniffManifest(resp.Content) is { } mk)
                {
                    candidates.Add(new MediaCandidate(resp.FinalUrl, mk));
                }
                else
                {
                    meta = PageScanner.Scan(resp.Content, resp.FinalUrl, _svc.Options.MaxCandidatesPerPage, requiredProgram);
                    if (requiredProgram is null && PublicMetaEmbed.IsFacebookPlugin(request.Url))
                    {
                        var target = PublicMetaEmbed.DirectTarget(request.Url);
                        if (target is null || !PublicMetaEmbed.SameEmbed(target, resp.FinalUrl))
                            return MediaDiscoveryResult.Failure(MediaErrors.SourceChanged("Facebook embed identity could not be established."));
                        var exactEmbed = PublicMetaEmbed.Read(target, resp.Content);
                        if (exactEmbed.Refused) return MediaDiscoveryResult.Failure(MediaErrors.AuthRequired("The embed explicitly restricts this media."));
                        if (exactEmbed.Candidates.Count == 0)
                            return MediaDiscoveryResult.Failure(MediaErrors.NoMedia("Facebook embed did not identify a verified single video.", true));
                        meta.Candidates.Clear();
                        meta.Embeds.Clear();
                        meta.Candidates.AddRange(exactEmbed.Candidates);
                        meta.VerifiedPostId = target.Id;
                        exactAdapterRecord = true;
                        candidates.AddRange(exactEmbed.Candidates);
                    }
                    // The browser route failed its own budget/validation. Admit only
                    // *new* exact-record addresses; reinterpreting an observed
                    // range without its original validator would erase a constraint.
                    if (requiredProgram is not null && browser is { Candidates.Count: > 0 })
                    {
                        var tried = browser.Candidates.Select(c => c.Url.AbsoluteUri).ToHashSet(StringComparer.Ordinal);
                        candidates.AddRange(meta.Candidates.Where(c => !tried.Contains(c.Url.AbsoluteUri)));
                    }
                    else if (!exactAdapterRecord) candidates.AddRange(meta.Candidates);
                    request.Publish(new DiscoveryProgress(meta.Title, meta.Thumbnail));
                }
            }
        }

        var ctx = candidateContext ?? browser?.Context
            ?? (meta is not null || exactAdapterRecord ? new MediaRequestContext { Referer = UrlUtil.WithoutFragment(pageUrl).AbsoluteUri } : MediaRequestContext.Empty);
        if (!exactAdapterRecord && requiredProgram is null && additionalCandidates is not null) candidates.AddRange(additionalCandidates);

        // Negative evidence (muted loops, isolated fragments) must not consume the bounded probe and manifest
        // budget. An exact browser asset group is one verified program and keeps its order.
        HashSet<MediaCandidate> observed = includeBrowserCandidates && browser is not null ? new(browser.Candidates) : [];
        IReadOnlyList<MediaCandidate> ordered = request.Options.ExactBrowserAssetGroup ? candidates
            : SourcePrioritizer.Order(candidates, candidate => Describe(candidate, observed.Contains(candidate)));
        var outcome = await _svc.Candidates.ProcessAsync(ordered, ctx, ct, request.Options.ExactBrowserAssetGroup,
            request.Options.ExpectedPlaybackDuration, request.Options.CollectPlaybackSamples).ConfigureAwait(false);
        // An exact record may retain obsolete vocabulary fields alongside a
        // new delivery address. Retry only same-record proposals on a clean
        // structural miss, never on access/policy/transport refusals.
        if (!exactAdapterRecord && meta is not null && outcome.Representations.Count == 0 && outcome.Problems.Count > 0
            && outcome.Problems.All(IsStructuralDeliveryMiss))
        {
            var tried = candidates.Select(c => c.Url).Concat(browser?.Candidates.Select(c => c.Url) ?? []).ToHashSet();
            PageMetadata? bound = requiredProgram is not null ? meta : null;
            if (bound is null && request.PageResponse is { IsText: true } document
                && PlayerConfigDiscovery.ExactProgramId(request.Url) is { } exact
                && PlayerConfigDiscovery.ExactProgramId(document.FinalUrl) == exact
                && document.FinalUrl.GetLeftPart(UriPartial.Authority) == request.Url.GetLeftPart(UriPartial.Authority))
            {
                // Generic sites can repair a dead recognized address too, but
                // only if that address belonged to the exact requested record.
                var exactMeta = PageScanner.Scan(document.Content, document.FinalUrl, _svc.Options.MaxCandidatesPerPage, exact);
                if (exactMeta.Candidates.Any(c => tried.Contains(c.Url))) bound = exactMeta;
            }
            var recovery = bound?.ExactRecoveryCandidates.Where(c => !tried.Contains(c.Url)).ToArray() ?? [];
            if (recovery.Length > 0)
            {
                candidates.AddRange(recovery);
                outcome = await _svc.Candidates.ProcessAsync(recovery, ctx, ct).ConfigureAwait(false);
                if (outcome.Representations.Count > 0) meta = bound;
            }
        }
        if (request.Options.ExactBrowserAssetGroup
            && outcome.Problems.FirstOrDefault(problem => problem.Code == MediaErrorCode.InvalidInput) is { } invalid)
            return MediaDiscoveryResult.Failure(invalid);

        // A partially verified Meta group must not silently turn into a silent-video choice.
        if (request.Options.ExactBrowserAssetGroup && BrowserAssetIdentity.IsMetaPage(request.Url))
        {
            if (outcome.Problems.Count > 0)
                return MediaDiscoveryResult.Failure(PickError(outcome, candidates.Count, true));
            // The verified audio sibling means this video is a split rendition,
            // not a standalone silent program.
            if (outcome.Representations.Any(r => r.Content == StreamContent.AudioOnly))
                for (int i = 0; i < outcome.Representations.Count; i++)
                    if (outcome.Representations[i].Content == StreamContent.VideoOnly)
                        outcome.Representations[i] = outcome.Representations[i] with { StandaloneVideo = false };
        }
        if (outcome.Representations.Count == 0 && !exactAdapterRecord)
        {
            // The exact public post can have a live embed after its own
            // candidates expired or disappeared. The canonical identity and
            // the embed's own record must each match before it can supply media.
            if (requiredProgram is null && request.Browser is null && !request.GenericPageExhausted
                && request.Options.ResolveEmbeds && request.Options.EmbedDepth == 0
                && !ctx.HasCredentials && meta is not null
                && (candidates.Count == 0 || outcome.Problems.Count > 0)
                && outcome.Problems.All(IsStructuralDeliveryMiss)
                && PublicMetaEmbed.Find(request.Url, request.PageResponse) is { } target)
            {
                request.GenericPageExhausted = true;
                HttpTextResponse embed;
                try { embed = await _svc.Http.GetStringAsync(target.Embed, null, ct, accept: PageAccept).ConfigureAwait(false); }
                catch (MediaResolverException ex) { return MediaDiscoveryResult.Failure(ex.Error); }
                if (!embed.IsSuccess) return MediaDiscoveryResult.Failure(MediaErrors.FromHttpStatus(embed.StatusCode, embed.FinalUrl));
                if (!embed.IsText || !PublicMetaEmbed.SameEmbed(target, embed.FinalUrl))
                    return MediaDiscoveryResult.Failure(MediaErrors.SourceChanged("The public embed did not match the requested post."));
                var recovered = PublicMetaEmbed.Read(target, embed.Content);
                if (recovered.Refused) return MediaDiscoveryResult.Failure(MediaErrors.AuthRequired("The public embed explicitly restricts this media."));
                if (recovered.Candidates.Count == 0)
                    return MediaDiscoveryResult.Failure(PickError(outcome, candidates.Count, false));
                var embedContext = new MediaRequestContext { Referer = target.Embed.AbsoluteUri };
                outcome = await _svc.Candidates.ProcessAsync(recovered.Candidates, embedContext, ct).ConfigureAwait(false);
                if (outcome.Representations.Count == 0)
                    return MediaDiscoveryResult.Failure(PickError(outcome, recovered.Candidates.Count, false));
                meta.VerifiedPostId = target.Id;
            }
        }
        if (outcome.Representations.Count == 0)
        {
            // An unrelated iframe is not a recovery for a refused resource,
            // nor for an explicitly selected adapter record.
            bool structuralMiss = outcome.Problems.All(IsStructuralDeliveryMiss);
            var embedded = requiredProgram is null && !exactAdapterRecord && structuralMiss
                ? await TryEmbedsAsync(request, meta, ct).ConfigureAwait(false) : null;
            if (embedded is not null) return embedded;
            if (requiredProgram is null && request.Browser is null && candidates.Count == 0 && meta is not null)
                request.GenericPageExhausted = true;
            return MediaDiscoveryResult.Failure(PickError(outcome, candidates.Count, browser is not null));
        }

        // Credentials remain scoped by the HTTP client. Player metadata and
        // tracks from a failed browser binding are not properties of this post.
        var boundBrowser = requiredProgram is null && !exactAdapterRecord ? browser : null;
        string title = boundBrowser?.Title ?? meta?.Title ?? TitleFromUrl(request.Url);
        var subtitles = new List<SubtitleTrack>();
        if (request.Options.IncludeSubtitles)
        {
            subtitles.AddRange(outcome.Subtitles);
            if (meta is not null && !exactAdapterRecord) subtitles.AddRange(meta.Subtitles);
            if (boundBrowser is not null) subtitles.AddRange(boundBrowser.Subtitles);
        }

        double? candidateDuration = candidates.Select(c => c.DurationSeconds).FirstOrDefault(d => d is not null);
        var item = new MediaItem
        {
            SourceUrl = request.Url,
            Provider = "generic",
            VerifiedPostId = meta?.VerifiedPostId,
            Title = title,
            Description = meta?.Description,
            Duration = outcome.Duration ?? meta?.Duration ?? TextUtil.Seconds(candidateDuration),
            Thumbnail = meta?.Thumbnail,
            Representations = outcome.Representations,
            AudioTracks = outcome.AudioTracks.Concat(boundBrowser?.AudioTracks ?? []).ToList(),
            Subtitles = subtitles
        };
        return MediaDiscoveryResult.FromItem(item, outcome.Problems, browser?.Warnings);
    }

    private async Task<MediaDiscoveryResult?> TryEmbedsAsync(MediaDiscoveryRequest request, PageMetadata? meta, CancellationToken ct)
    {
        if (meta is null || meta.Embeds.Count == 0 || !request.Options.ResolveEmbeds
            || request.Options.EmbedDepth >= 1 || _svc.EmbeddedResolver is null)
            return null;

        foreach (var embed in meta.Embeds.Take(3))
        {
            var r = await _svc.EmbeddedResolver(new MediaDiscoveryRequest
            {
                Url = embed,
                Options = new DiscoveryOptions
                {
                    ResolveEmbeds = false,
                    EmbedDepth = request.Options.EmbedDepth + 1,
                    CollectionIntent = CollectionIntent.ItemOnly,
                    IncludeSubtitles = request.Options.IncludeSubtitles
                }
            }, ct).ConfigureAwait(false);
            if (r.IsSuccess) return r;
        }
        return null;
    }

    private static SourceEvidence Describe(MediaCandidate candidate, bool observed) => new(
        candidate.Url.AbsoluteUri,
        observed ? SourceProvenance.PlayerGeneration : SourceProvenance.PageStructure,
        UrlUtil.Extension(candidate.Url) is "m4s" or "cmfv" or "cmfa" ? SourceShape.Fragment : candidate.Kind switch
        {
            CandidateKind.Direct => SourceShape.Direct,
            CandidateKind.Hls => SourceShape.Hls,
            CandidateKind.Dash => SourceShape.Dash,
            _ => SourceShape.Unknown,
        },
        IncidentalLoop: candidate.MutedLoop);

    private static bool IsStructuralDeliveryMiss(MediaError error) =>
        error.Code is MediaErrorCode.NoDownloadableMedia or MediaErrorCode.SourceExpired
        || error.Code == MediaErrorCode.VideoUnavailable && error.HttpStatus is 404 or 410;

    private static MediaError PickError(CandidateOutcome outcome, int candidateCount, bool browserMode)
    {
        var specific = outcome.Problems.FirstOrDefault(p => p.Code is
            MediaErrorCode.DrmProtected or MediaErrorCode.LiveStreamNotSupported or MediaErrorCode.UnsupportedManifest
            or MediaErrorCode.LoginRequired or MediaErrorCode.AuthorizationRequired or MediaErrorCode.VideoUnavailable
            or MediaErrorCode.RateLimited or MediaErrorCode.RegionRestricted or MediaErrorCode.ResponseTooLarge
            or MediaErrorCode.BlockedBySecurityPolicy);
        if (specific is not null) return specific;
        if (candidateCount == 1 && outcome.Problems is [var problem]
            && (problem.IsFragmentInsteadOfFile || problem.Code is MediaErrorCode.NetworkFailure or MediaErrorCode.SourceExpired))
            return problem;

        string diag = candidateCount == 0
            ? "No media tags, metadata or manifest URLs were found in the page"
            : $"{candidateCount} candidate(s) found but none verified as media" + (outcome.Problems.Count > 0 ? $": {outcome.Problems[0].Diagnostic}" : "");
        return MediaErrors.NoMedia(diag, browserMayHelp: !browserMode);
    }

    private static CandidateKind? SniffManifest(string content)
    {
        var head = content.AsSpan(0, Math.Min(content.Length, 2048)).TrimStart('\uFEFF').TrimStart();
        if (head.StartsWith("#EXTM3U", StringComparison.Ordinal)) return CandidateKind.Hls;
        if (head.IndexOf("<MPD", StringComparison.Ordinal) >= 0) return CandidateKind.Dash;
        return null;
    }

    private static string TitleFromUrl(Uri url)
    {
        string last = url.Segments.Length > 0 ? Uri.UnescapeDataString(url.Segments[^1]).Trim('/') : "";
        string stem = Path.GetFileNameWithoutExtension(last);
        return string.IsNullOrWhiteSpace(stem) ? url.Host : stem;
    }
}
