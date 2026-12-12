using System.Text.Json;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Discovery;
using Vesper.MediaResolver.Formats;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Utilities;

namespace Vesper.MediaResolver.Extractors;

/// <summary>Reads public player state. No signature generation, challenge execution or authentication bypass.</summary>
internal sealed class TikTokAdapter : AdapterBase
{
    private const int MediaHeaderBytes = 256 * 1024;

    public static readonly AdapterDescriptor Descriptor = new(
        "tiktok", "TikTok", Matches, svc => new TikTokAdapter(svc),
        new AdapterCapabilities(
            Domains: ["tiktok.com", "vm.tiktok.com", "vt.tiktok.com"],
            UrlPatterns: ["tiktok.com/@{user}/video/{id}", "tiktok.com/embed/v2/{id}", "vm.tiktok.com/{code}", "vt.tiktok.com/{code}", "tiktok.com/t/{code}"],
            SingleItem: true, Playlist: false, AudioOnly: false, Subtitles: false,
            Authentication: "Public videos; optional explicitly authorized browser context",
            KnownUnsupported: ["user pages and collections", "photo posts", "private videos", "pages gated by captcha"],
            Notes: "Reads universal and legacy player state; preserves signed media URLs and alternate CDN addresses."));

    public TikTokAdapter(ResolverServices svc) : base(svc) { }

    private static bool Matches(Uri u) => UrlUtil.HostIs(u, "tiktok.com")
        && (u.Host.StartsWith("vm.", StringComparison.OrdinalIgnoreCase)
            || u.Host.StartsWith("vt.", StringComparison.OrdinalIgnoreCase)
            || u.AbsolutePath.StartsWith("/@", StringComparison.Ordinal) && u.AbsolutePath.Contains("/video/", StringComparison.Ordinal)
            || EmbedVideoId(u) is not null
            || u.AbsolutePath.StartsWith("/t/", StringComparison.Ordinal));

    public override bool CanHandle(Uri url) => Matches(url);

    public override Task<MediaDiscoveryResult> ResolveAsync(MediaDiscoveryRequest request, CancellationToken ct) =>
        ResolvePageAsync(request, request.Url, ct);

    // The resolver calls this only after the original response's exact-program
    // structural search has failed. Never navigate a login or different post.
    internal static Uri? AlternatePublicLayout(MediaDiscoveryRequest request)
    {
        if (request.PageResponse is not { IsText: true } page
            || VideoId(request.Url) is not { } id || VideoId(page.FinalUrl) != id
            || !request.Url.Host.Equals("www.tiktok.com", StringComparison.OrdinalIgnoreCase)
            || !page.FinalUrl.Host.Equals("www.tiktok.com", StringComparison.OrdinalIgnoreCase)
            || page.Content.Contains("captcha", StringComparison.OrdinalIgnoreCase)) return null;
        return new Uri("https://www.tiktok.com/embed/v2/" + id);
    }

    internal Task<MediaDiscoveryResult> ResolveAlternateAsync(MediaDiscoveryRequest request, Uri pageUrl, CancellationToken ct) =>
        ResolvePageAsync(request, pageUrl, ct, allowAlternate: false);

    private async Task<MediaDiscoveryResult> ResolvePageAsync(MediaDiscoveryRequest request, Uri pageUrl, CancellationToken ct, bool allowAlternate = true)
    {
        var page = await GetPageAsync(pageUrl, request.AuthContext, ct).ConfigureAwait(false);
        request.PageResponse = page;
        JsonDocument? state = null;
        JsonElement? item = null;
        try
        {
            string? embedId = EmbedVideoId(pageUrl);
            string? videoId = embedId ?? VideoId(pageUrl) ?? VideoId(page.FinalUrl) ?? EmbedVideoId(page.FinalUrl);
            var found = FindPlayerState(page.Content, videoId);
            state = found.Document;
            item = found.Item;
            // 10216 is a private post and 10222 a private account. Both are visible to a signed-in
            // account that has access, so neither is "unavailable": that verdict would end recovery.
            if (found.Status is 10216 or 10222 or 10223)
                return Fail(MediaErrors.LoginRequired("TikTok: private post or account"));
            if (found.Status == 10204)
                return Fail(ExplicitRegionRefusal(found.Message)
                    ? MediaErrors.Region("TikTok explicitly reported a regional restriction (10204).")
                    : MediaErrors.BrowserContext("TikTok page lookup returned 10204 without a confirmed regional restriction."));
            if (found.Status != 0)
                return Fail(MediaErrors.Unavailable($"TikTok statusCode {found.Status}: {found.Message}"));
            if (item is null)
            {
                if (page.Content.Contains("captcha", StringComparison.OrdinalIgnoreCase))
                    return Fail(MediaErrors.BrowserContext("TikTok returned a verification page. Complete verification in your browser; VESPER does not bypass it."));
                return Fail(MediaErrors.SourceChanged($"TikTok player state was not found{(found.Layout is null ? "" : $" in {found.Layout}")}. Refresh the page or update VESPER."));
            }
            var s = item;
            if (s.P("imagePost") is not null)
                return Fail(MediaErrors.NoMedia("This TikTok post is a photo slideshow, not a video", browserMayHelp: false));
            if (videoId is not null && s.P("id").Str() != videoId)
                return Fail(MediaErrors.NoMedia("The TikTok player did not identify the requested video.", browserMayHelp: false));
            var video = s.P("video");
            // A restricted post keeps its caption and artwork but withholds the player from signed-out visitors.
            if (video is not { ValueKind: JsonValueKind.Object } && s.P("isContentClassified").Bool() == true)
                return Fail(MediaErrors.LoginRequired("TikTok shows this post only to signed-in accounts"));
            request.Publish(new DiscoveryProgress(s.P("desc").Str(), Address(video.P("cover"))));

            var auth = request.AuthContext;
            MediaRequestContext ContextFor(Uri target)
            {
                // CookieContainer preserves the server's Domain/Path/Secure/expiry rules. Anonymous
                // .tiktok.com sessions work on its media subdomains; host-only cookies stay host-only.
                string issued = page.SessionCookies.GetCookieHeader(target);
                var primary = auth.PrimaryCredentialsFor(target);
                // Do not promote an exact-path CDN cookie to a host-wide Cookie
                // header. Preserve other validated paths for legitimate redirects.
                var scoped = new Dictionary<string, string>(auth.HostCookies, StringComparer.Ordinal);
                string path = target.GetLeftPart(UriPartial.Path);
                if (target.Scheme == "https" && !scoped.ContainsKey(path)
                    && primary?.GetValueOrDefault("Cookie") is null && issued.Length is > 0 and <= 8192)
                    scoped[path] = issued;
                return new MediaRequestContext
                {
                    Referer = page.FinalUrl.AbsoluteUri,
                    Origin = auth.Origin,
                    UserAgent = auth.UserAgent ?? Options.UserAgent,
                    CookieHeader = primary?.GetValueOrDefault("Cookie"),
                    HostCookies = scoped,
                    SensitiveHeaders = primary?.GetValueOrDefault("Authorization") is { } authorization
                        ? new Dictionary<string, string> { ["Authorization"] = authorization }
                        : MediaRequestContext.Empty.SensitiveHeaders,
                    CredentialOrigin = new Uri(target.GetLeftPart(UriPartial.Authority)), CredentialHosts = [target.Host]
                };
            }
            var reps = new List<MediaRepresentation>();
            bool verifiedCompletePlayback = false;
            bool incompleteFormats = false;
            var problems = new List<MediaError>();
            // Addresses that answered but were not this video. They explain a failure only when
            // nothing more specific is known, and never change which recovery is attempted.
            var unusable = new List<MediaError>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            using var probeDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeDeadline.CancelAfter(TimeSpan.FromSeconds(12));
            int budget = Math.Min(8, Options.MaxCandidatesPerPage);
            // The page's own player address is the one known to play. Failing mirrors of alternate
            // qualities must not spend the whole allowance before it is tried.
            var play = video.P("playAddr");
            var download = video.P("downloadAddr");
            if (!Addresses(download).Any()) download = video.P("download").P("url");
            bool hasPlay = Addresses(play).Any();
            bool hasDownload = Addresses(download).Any();
            int reserved = Math.Min(budget, (hasPlay ? 1 : 0) + (hasDownload ? 1 : 0));
            int downloadReserve = hasDownload && (!hasPlay || budget >= 2) ? 1 : 0;
            async Task AddAddressesAsync(JsonElement? address, string id, JsonElement? bitrate = null, int floor = 0,
                Uri? only = null, CancellationToken? timeBudget = null)
            {
                // CDN mirrors first; a site API address is a last resort (see IsSiteApiAddress).
                foreach (Uri url in Addresses(address).Take(6).OrderBy(IsSiteApiAddress).Take(4))
                {
                    if (budget <= floor) return;
                    if (only is not null && url != only) continue;
                    if (IsSiteApiAddress(url) && reps.Count > 0) continue;
                    if (!seen.Add(url.AbsoluteUri)) continue;
                    budget--;
                    var ctx = ContextFor(url);
                    ProbeResult probe;
                    byte[]? start;
                    try
                    {
                        if (ExpiryParser.FromUrl(url) is { } expires && expires <= Svc.Now)
                        {
                            problems.Add(MediaErrors.Expired("TikTok supplied an already expired media URL"));
                            continue;
                        }
                        (probe, start) = await Http.ProbeWithStartAsync(url, ctx, MediaHeaderBytes, timeBudget ?? probeDeadline.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && probeDeadline.IsCancellationRequested)
                    {
                        budget = 0;
                        problems.Add(MediaErrors.Network("Timed out checking TikTok's media sources"));
                        return;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeBudget is { IsCancellationRequested: true })
                    {
                        // This was an interrupted probe, not a rejected source.
                        // A later normal-budget retry may use the remaining
                        // count allowance; never add a ninth candidate.
                        seen.Remove(url.AbsoluteUri);
                        problems.Add(MediaErrors.Network("The first TikTok playback probe timed out."));
                        return;
                    }
                    catch (MediaResolverException ex)
                    {
                        if (ex.Error.Code == MediaErrorCode.RateLimited) throw;
                        problems.Add(ex.Error);
                        continue;
                    }
                    if (timeBudget is { IsCancellationRequested: true } && !probeDeadline.IsCancellationRequested)
                    {
                        seen.Remove(url.AbsoluteUri);
                        problems.Add(MediaErrors.Network("The first TikTok playback probe timed out."));
                        return;
                    }
                    if (!probe.IsSuccess)
                    {
                        problems.Add(probe.InvalidExtent
                            ? MediaErrors.NoMedia("TikTok returned an invalid byte range.", browserMayHelp: true)
                            : MediaErrors.FromHttpStatus(probe.StatusCode, url));
                        continue;
                    }
                    if (probe.ContentLength is 0)
                    {
                        unusable.Add(MediaErrors.NoMedia("TikTok returned an empty media response.", browserMayHelp: true));
                        continue;
                    }
                    // A status alone cannot distinguish a video from a challenge page, and neither can the
                    // declared type: signed CDN paths carry no extension, and edges answer with generic,
                    // missing or differently cased types. The leading bytes decide; the header is a hint.
                    string? declared = probe.ContentType?.Trim().ToLowerInvariant();
                    if (!StartsWithFileTypeBox(start) && declared is not ("video/mp4" or "application/mp4")
                        && !(declared == "application/octet-stream" && UrlUtil.Extension(probe.FinalUrl) == "mp4"))
                    {
                        unusable.Add(MediaErrors.NoMedia(
                            $"TikTok answered a media address with {declared ?? "no declared type"} and no MP4 signature.", browserMayHelp: true));
                        continue;
                    }
                    var expiry = ExpiryParser.Earliest(url, probe.FinalUrl);
                    if (expiry is { } end && end <= Svc.Now)
                    {
                        problems.Add(MediaErrors.Expired("TikTok redirected to an expired media URL"));
                        continue;
                    }
                    if (Mp4HeaderFacts.DirectFileProblem(url, probe, start, out bool layoutUnverified) is { } problem)
                    {
                        problems.Add(problem);
                        continue;
                    }
                    var facts = start is null ? null : await Mp4HeaderFacts.ReadAsync(Http, url, ctx, probe, start,
                        MediaHeaderBytes, timeBudget ?? probeDeadline.Token, ct).ConfigureAwait(false);
                    if (timeBudget is { IsCancellationRequested: true } && !probeDeadline.IsCancellationRequested)
                    {
                        seen.Remove(url.AbsoluteUri);
                        problems.Add(MediaErrors.Network("The first TikTok playback inspection timed out."));
                        return;
                    }
                    if (Mp4HeaderFacts.SamplesOutsideExtent(facts, probe.ContentLength))
                    {
                        problems.Add(MediaErrors.NoMedia("TikTok returned a byte slice rather than the complete MP4.", true));
                        continue;
                    }
                    if (facts is { Encrypted: true })
                    {
                        problems.Add(MediaErrors.Drm("TikTok states that this MP4 has encrypted tracks"));
                        continue;
                    }
                    // A matching representation's declared size is corroboration, not proof.
                    // Do not reject a structurally verified file because a site estimate is stale.
                    long? declaredSize = address.P("DataSize").Long();
                    if ((facts is null || layoutUnverified) && declaredSize is > 0
                        && probe.ContentLength is > 0 && probe.ContentLength.Value < declaredSize.Value / 2)
                    {
                        problems.Add(MediaErrors.NoMedia("TikTok returned substantially fewer bytes than the advertised representation.", true));
                        continue;
                    }
                    if (facts is { HasVideo: false })
                    {
                        unusable.Add(MediaErrors.NoMedia("TikTok answered a video address with an audio-only file.", browserMayHelp: true));
                        continue;
                    }
                    string? codec = bitrate.P("CodecType").Str() ?? video.P("codecType").Str();
                    string? normalized = codec?.StartsWith("h265", StringComparison.OrdinalIgnoreCase) == true
                        || codec?.StartsWith("bytevc1", StringComparison.OrdinalIgnoreCase) == true ? "h265"
                        : CodecInfo.NormalizeVideo(codec);
                    reps.Add(new MediaRepresentation
                    {
                        Id = id, Url = url,
                        Protocol = StreamProtocol.Http, Content = facts is { HasAudio: false } ? StreamContent.VideoOnly : StreamContent.VideoAndAudio,
                        AudioUnverified = facts is null,
                        Mp4LayoutVerified = facts is not null && !layoutUnverified,
                        StandaloneVideo = facts is { HasVideo: true, HasAudio: false, CompleteFileCandidate: true } && !layoutUnverified,
                        Container = "mp4", VideoCodec = facts?.VideoCodec ?? normalized, AudioCodec = facts?.AudioCodec,
                        Hdr = facts?.Hdr ?? HdrKind.Sdr,
                        DeliveryId = url.GetLeftPart(UriPartial.Authority),
                        Width = facts?.Width ?? (address.P("Width") ?? address.P("width")).Int() ?? (bitrate is null ? video.P("width").Int() : null),
                        Height = facts?.Height ?? (address.P("Height") ?? address.P("height")).Int() ?? (bitrate is null ? video.P("height").Int() : null),
                        FrameRate = bitrate.P("BitrateFPS").Int(),
                        BitrateKbps = (bitrate.P("Bitrate").Int() ?? video.P("bitrate").Int()) is { } bps ? bps / 1000 : null,
                        FileSize = probe.ContentLength ?? declaredSize, FileSizeIsEstimate = probe.ContentLength is null,
                        ExpiresAt = expiry, Context = ctx
                    });
                    verifiedCompletePlayback = facts is { HasVideo: true, HasAudio: true, Encrypted: false,
                        CompleteFileCandidate: true, Width: > 0, Height: > 0, VideoCodec: "h264", AudioCodec: "aac" }
                        && !layoutUnverified && probe.ContentLength is > 0;
                    request.Publish(new DiscoveryProgress(RepresentationCount: reps.Count));
                    break; // These addresses are mirrors of the same advertised representation, not qualities.
                }
            }
            var bitrates = video.P("bitrateInfo").Items().Take(6).ToArray();
            int firstQuality = -1;
            bool playVerified = false;
            bool firstOnly = request.Options.FirstVerifiedFormat && videoId is not null
                && request.Options.CollectionIntent == CollectionIntent.ItemOnly
                && !request.Options.ExactBrowserSource && !request.Options.ExactBrowserAssetGroup
                && !request.Options.CollectPlaybackSamples;
            if ((request.Options.PreferPlaybackFirst || firstOnly) && bitrates.Length > 0 && budget > downloadReserve)
            {
                Uri? first = Addresses(play).Take(6).OrderBy(IsSiteApiAddress).Take(4)
                    .FirstOrDefault(url => !IsSiteApiAddress(url));
                if (first is not null)
                {
                    // When a playback address is also an advertised quality,
                    // keep the richer representation metadata and its identity.
                    int[] matches = Enumerable.Range(0, bitrates.Length).Where(i =>
                        Addresses(bitrates[i].P("PlayAddr") ?? bitrates[i].P("playAddr")).Take(6).Contains(first)).ToArray();
                    if (matches.Length <= 1)
                    {
                        int quality = matches.Length == 1 ? matches[0] : -1;
                        JsonElement? b = quality >= 0 ? bitrates[quality] : null;
                        var address = b is null ? play : b.P("PlayAddr") ?? b.P("playAddr");
                        bool preferredMirror = quality < 0 || Addresses(address).Take(6).OrderBy(IsSiteApiAddress).FirstOrDefault() == first;
                        if (preferredMirror && !IsUnplayableCodec(b.P("CodecType").Str() ?? video.P("codecType").Str())
                            && !IsUnplayableCodec(address.P("UrlKey").Str()))
                        {
                            using var early = CancellationTokenSource.CreateLinkedTokenSource(probeDeadline.Token);
                            early.CancelAfter(TimeSpan.FromSeconds(2));
                            string id = quality < 0 ? "tiktok-play" : $"tiktok-{b.P("GearName").Str() ?? "quality"}-{quality}";
                            await AddAddressesAsync(address, id, b, downloadReserve, first, early.Token).ConfigureAwait(false);
                            playVerified = reps.Count > 0;
                            if (playVerified)
                            {
                                firstQuality = quality;
                                reserved = Math.Min(budget, downloadReserve);
                                incompleteFormats = firstOnly && verifiedCompletePlayback
                                    && (bitrates.Length > (firstQuality >= 0 ? 1 : 0) || hasDownload);
                            }
                        }
                    }
                }
            }
            int index = 0;
            foreach (var b in incompleteFormats ? Array.Empty<JsonElement>() : bitrates)
            {
                if (index == firstQuality) { index++; continue; }
                var mirrors = b.P("PlayAddr") ?? b.P("playAddr");
                // bytevc2 is ByteDance's private VVC variant. No standard decoder plays it, so offering
                // it as the best quality would deliver a file that cannot be opened. Spend no probe on it.
                if (IsUnplayableCodec(b.P("CodecType").Str()) || IsUnplayableCodec(mirrors.P("UrlKey").Str()))
                    unusable.Add(MediaErrors.NoMedia("TikTok offered a quality only in its proprietary bytevc2 codec.", browserMayHelp: true));
                else
                    await AddAddressesAsync(mirrors, $"tiktok-{b.P("GearName").Str() ?? "quality"}-{index}", b, reserved).ConfigureAwait(false);
                index++;
            }
            if (!playVerified) await AddAddressesAsync(play, "tiktok-play", floor: downloadReserve).ConfigureAwait(false);
            if (!incompleteFormats) await AddAddressesAsync(download, "tiktok-download").ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            string? author = s.P("author").P("uniqueId").Str() ?? s.P("author").Str();
            if (reps.Count == 0)
            {
                // The embed may be cached with expired signed URLs. Retry once
                // through the public canonical post named by its verified item.
                // Do not retry refusals, protection, or rate limits.
                if (allowAlternate && embedId is not null && problems.Count > 0
                    && problems.All(problem => problem.Code == MediaErrorCode.SourceExpired)
                    && author is { Length: > 0 and <= 64 }
                    && author.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.'))
                {
                    var canonical = new Uri(pageUrl.GetLeftPart(UriPartial.Authority) + "/@" + author + "/video/" + embedId);
                    return await ResolvePageAsync(request, canonical, ct, allowAlternate: false).ConfigureAwait(false);
                }
                return Fail(problems.FirstOrDefault(problem => problem.Code is not (MediaErrorCode.VideoUnavailable or MediaErrorCode.NoDownloadableMedia))
                    ?? problems.FirstOrDefault()
                    ?? unusable.FirstOrDefault()
                    ?? MediaErrors.NoMedia("TikTok supplied title and artwork but no verified media URL.", browserMayHelp: true));
            }
            string desc = s.P("desc").Str() ?? "";
            return MediaDiscoveryResult.FromItem(new MediaItem
            {
                SourceUrl = page.FinalUrl, Provider = "tiktok", MediaId = s.P("id").Str(),
                Title = string.IsNullOrWhiteSpace(desc) ? $"TikTok video by @{author}" : desc,
                Description = desc, Uploader = author,
                Duration = video.P("duration").Int() is { } d ? TimeSpan.FromSeconds(d) : null,
                Thumbnail = Address(video.P("cover")) ?? Address(video.P("originCover")), Representations = reps, HasMoreUnverifiedFormats = incompleteFormats
            });
        }
        finally { state?.Dispose(); }
    }

    private static Uri? Address(JsonElement? address) => Addresses(address).FirstOrDefault();

    private static bool ExplicitRegionRefusal(string? message) =>
        message is not null && (message.Contains("region", StringComparison.OrdinalIgnoreCase)
            || message.Contains("country", StringComparison.OrdinalIgnoreCase)
            || message.Contains("territory", StringComparison.OrdinalIgnoreCase));

    private static (JsonDocument? Document, JsonElement? Item, int Status, string? Message, string? Layout)
        FindPlayerState(string html, string? videoId)
    {
        var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tag in HtmlScanner.Scan(html))
        {
            if (tag.IsClosing || tag.Name != "script") continue;
            string? id = tag.Attr("id");
            if (id is "__UNIVERSAL_DATA_FOR_REHYDRATION__" or "SIGI_STATE" or "sigi-persisted-data" or "__NEXT_DATA__")
                scripts.TryAdd(id, tag.Body ?? string.Empty);
        }

        JsonElement? mismatched = null;
        string? mismatchedLayout = null;
        string? ambiguousLayout = null, ambiguousMessage = null;
        foreach (var (layout, id) in new[]
        {
            ("universal", "__UNIVERSAL_DATA_FOR_REHYDRATION__"),
            ("sigi", "SIGI_STATE"),
            ("sigi", "sigi-persisted-data"),
            ("next", "__NEXT_DATA__")
        })
        {
            if (!scripts.TryGetValue(id, out string? json) || JsonExt.TryParse(json) is not { } document) continue;
            var found = FindItem(document.RootElement, layout, videoId);
            if (found.Status == 10204 && !ExplicitRegionRefusal(found.Message))
            {
                ambiguousLayout ??= layout;
                ambiguousMessage ??= found.Message;
                document.Dispose();
                continue;
            }
            if (found.Status != 0)
                return (document, found.Item, found.Status, found.Message, layout);
            if (found.Item is { } known && (videoId is null || known.P("id").Str() == videoId))
                return (document, known, 0, found.Message, layout);
            // Embed hydration can wrap the exact item in a different object. Search only
            // the recognized public state document, and require the requested ID and video.
            if (videoId is not null && FindExactVideo(document.RootElement, videoId) is { } exact)
                return (document, exact, 0, null, layout + "-exact-item");
            // A neighboring post in one state document is not a verdict on
            // another recognized layout. Retain only the first mismatched item
            // to preserve the existing typed wrong-item failure if all miss.
            if (found.Item is { } wrong && mismatched is null)
            {
                mismatched = wrong.Clone();
                mismatchedLayout = layout;
            }
            document.Dispose();
        }
        if (ambiguousLayout is not null) return (null, null, 10204, ambiguousMessage, ambiguousLayout);
        return (null, mismatched, 0, null, mismatchedLayout);
    }

    private static JsonElement? FindExactVideo(JsonElement root, string id)
    {
        var pending = new Stack<(JsonElement Node, int Depth)>();
        pending.Push((root, 0));
        int budget = 12000;
        while (pending.Count > 0 && budget-- > 0)
        {
            var (node, depth) = pending.Pop();
            if (node.ValueKind == JsonValueKind.Object && node.P("id").Str() == id
                && node.P("video") is { ValueKind: JsonValueKind.Object }) return node;
            if (depth >= 16) continue;
            if (node.ValueKind == JsonValueKind.Object)
                foreach (var property in node.EnumerateObject()) { if (pending.Count >= budget) break; pending.Push((property.Value, depth + 1)); }
            else if (node.ValueKind == JsonValueKind.Array)
                foreach (var child in node.EnumerateArray()) { if (pending.Count >= budget) break; pending.Push((child, depth + 1)); }
        }
        return null;
    }

    private static (JsonElement? Item, int Status, string? Message) FindItem(JsonElement root, string layout, string? videoId)
    {
        if (layout == "universal")
        {
            var scope = root.P("__DEFAULT_SCOPE__");
            var detail = scope.P("webapp.video-detail") ?? scope.P("webapp.reflow.video.detail");
            return (detail.P("itemInfo").P("itemStruct"), detail.P("statusCode").Int() ?? 0, detail.P("statusMsg").Str());
        }

        if (layout == "sigi")
        {
            var module = root.P("ItemModule");
            JsonElement? item = videoId is not null ? module.P(videoId) : null;
            item ??= videoId is null ? module.Props().Select(p => (JsonElement?)p.Value).FirstOrDefault() : null;
            return (item, root.P("VideoPage").P("statusCode").Int() ?? 0, root.P("VideoPage").P("statusMsg").Str());
        }

        var props = root.P("props").P("pageProps");
        return (props.P("itemInfo").P("itemStruct"), props.P("statusCode").Int() ?? 0, props.P("statusMsg").Str());
    }

    private static string? VideoId(Uri url)
    {
        string path = url.AbsolutePath;
        int at = path.IndexOf("/video/", StringComparison.Ordinal);
        if (at < 0) return null;
        string id = path[(at + 7)..].Trim('/');
        return id.Length is > 0 and <= 32 && id.All(char.IsAsciiDigit) ? id : null;
    }

    private static string? EmbedVideoId(Uri url)
    {
        string path = url.AbsolutePath;
        string? prefix = new[] { "/embed/v2/", "/player/v1/" }.FirstOrDefault(p => path.StartsWith(p, StringComparison.Ordinal));
        if (prefix is null) return null;
        string id = path[prefix.Length..].TrimEnd('/');
        return id.Length is > 0 and <= 32 && id.All(char.IsAsciiDigit) ? id : null;
    }

    private static IEnumerable<Uri> Addresses(JsonElement? address)
    {
        static Uri? ReadAddress(JsonElement? value)
        {
            var text = value.Str() ?? value.P("src").Str() ?? value.P("url").Str();
            return U(text?.StartsWith("//", StringComparison.Ordinal) == true ? "https:" + text : text);
        }
        if (ReadAddress(address) is { } direct) { yield return direct; yield break; }
        var entries = address is { ValueKind: JsonValueKind.Array } ? address
            : address.P("UrlList") ?? address.P("urlList") ?? address.P("url_list");
        foreach (var entry in entries.Items().Take(8))
            if (ReadAddress(entry) is { } url) yield return url;
    }

    // TikTok lists https://www.tiktok.com/aweme/v1/play/ beside its CDN mirrors. It answers a
    // signed-out client with a challenge page. Bytes are verified here, so it stays available,
    // but only after every mirror and never once a verified representation exists.
    private static bool IsSiteApiAddress(Uri url) => url.Host.Equals("www.tiktok.com", StringComparison.OrdinalIgnoreCase)
        && url.AbsolutePath.TrimEnd('/').Equals("/aweme/v1/play", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnplayableCodec(string? value) => value?.Contains("bytevc2", StringComparison.OrdinalIgnoreCase) == true;

    // A well-formed file-type box at offset zero. A challenge page or a JSON error cannot carry one.
    private static bool StartsWithFileTypeBox(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length < 16 || !prefix[4..8].SequenceEqual("ftyp"u8)) return false;
        uint size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(prefix);
        if (size < 16 || size > 4096 || size % 4 != 0) return false;
        foreach (byte brand in prefix[8..12]) if (brand is < 0x20 or > 0x7E) return false;
        return true;
    }
}
