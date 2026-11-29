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
            if (found.Status is 10222 or 10223)
                return Fail(MediaErrors.LoginRequired("TikTok: private video"));
            if (found.Status == 10204)
                return Fail(MediaErrors.Region($"TikTok statusCode 10204: {found.Message} (not available from this network or region)"));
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
            request.Publish(new DiscoveryProgress(s.P("desc").Str(), Address(video.P("cover"))));

            var auth = request.AuthContext;
            MediaRequestContext ContextFor(Uri target)
            {
                // CookieContainer preserves the server's Domain/Path/Secure/expiry rules. Anonymous
                // .tiktok.com sessions work on its media subdomains; host-only cookies stay host-only.
                string issued = page.SessionCookies.GetCookieHeader(target);
                var primary = auth.PrimaryCredentialsFor(target);
                string? cookie = auth.CookieFor(target) ?? (issued.Length > 0 ? issued : null);
                return new MediaRequestContext
                {
                    Referer = page.FinalUrl.AbsoluteUri,
                    Origin = auth.Origin,
                    UserAgent = auth.UserAgent ?? Options.UserAgent,
                    CookieHeader = cookie is { Length: <= 8192 } ? cookie : null,
                    SensitiveHeaders = primary?.GetValueOrDefault("Authorization") is { } authorization
                        ? new Dictionary<string, string> { ["Authorization"] = authorization }
                        : MediaRequestContext.Empty.SensitiveHeaders,
                    CredentialOrigin = new Uri(target.GetLeftPart(UriPartial.Authority)), CredentialHosts = [target.Host]
                };
            }
            var reps = new List<MediaRepresentation>();
            var problems = new List<MediaError>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            using var probeDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeDeadline.CancelAfter(TimeSpan.FromSeconds(12));
            int budget = Math.Min(8, Options.MaxCandidatesPerPage);
            async Task AddAddressesAsync(JsonElement? address, string id, JsonElement? bitrate = null)
            {
                foreach (Uri url in Addresses(address).Take(4))
                {
                    if (!seen.Add(url.AbsoluteUri)) continue;
                    if (budget <= 0) return;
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
                        (probe, start) = await Http.ProbeWithStartAsync(url, ctx, 16 * 1024, probeDeadline.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && probeDeadline.IsCancellationRequested)
                    {
                        budget = 0;
                        problems.Add(MediaErrors.Network("Timed out checking TikTok's media sources"));
                        return;
                    }
                    catch (MediaResolverException ex)
                    {
                        if (ex.Error.Code == MediaErrorCode.RateLimited) throw;
                        problems.Add(ex.Error);
                        continue;
                    }
                    if (!probe.IsSuccess)
                    {
                        problems.Add(probe.InvalidExtent
                            ? MediaErrors.NoMedia("TikTok returned an invalid byte range.", browserMayHelp: true)
                            : MediaErrors.FromHttpStatus(probe.StatusCode, url));
                        continue;
                    }
                    // HEAD metadata and a status alone cannot distinguish a video from a challenge page.
                    if (probe.ContentLength is 0 || probe.ContentType is not ("video/mp4" or "application/mp4" or "application/octet-stream")
                        || probe.ContentType == "application/octet-stream" && UrlUtil.Extension(probe.FinalUrl) != "mp4") continue;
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
                    var facts = start is null ? null : Mp4HeaderFacts.Read(start);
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
                    if (facts is { HasVideo: false }) continue;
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
                        DeliveryId = url.GetLeftPart(UriPartial.Authority),
                        Width = facts?.Width ?? (address.P("Width") ?? address.P("width")).Int() ?? (bitrate is null ? video.P("width").Int() : null),
                        Height = facts?.Height ?? (address.P("Height") ?? address.P("height")).Int() ?? (bitrate is null ? video.P("height").Int() : null),
                        FrameRate = bitrate.P("BitrateFPS").Int(),
                        BitrateKbps = (bitrate.P("Bitrate").Int() ?? video.P("bitrate").Int()) is { } bps ? bps / 1000 : null,
                        FileSize = probe.ContentLength ?? declaredSize, FileSizeIsEstimate = probe.ContentLength is null,
                        ExpiresAt = expiry, Context = ctx
                    });
                    break; // These addresses are mirrors of the same advertised representation, not qualities.
                }
            }
            int index = 0;
            foreach (var b in video.P("bitrateInfo").Items().Take(6))
            {
                await AddAddressesAsync(b.P("PlayAddr") ?? b.P("playAddr"), $"tiktok-{b.P("GearName").Str() ?? "quality"}-{index}", b).ConfigureAwait(false);
                index++;
            }
            await AddAddressesAsync(video.P("playAddr"), "tiktok-play").ConfigureAwait(false);
            await AddAddressesAsync(video.P("downloadAddr"), "tiktok-download").ConfigureAwait(false);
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
                    ?? MediaErrors.NoMedia("TikTok supplied title and artwork but no verified media URL.", browserMayHelp: true));
            }
            string desc = s.P("desc").Str() ?? "";
            return MediaDiscoveryResult.FromItem(new MediaItem
            {
                SourceUrl = page.FinalUrl, Provider = "tiktok", MediaId = s.P("id").Str(),
                Title = string.IsNullOrWhiteSpace(desc) ? $"TikTok video by @{author}" : desc,
                Description = desc, Uploader = author,
                Duration = video.P("duration").Int() is { } d ? TimeSpan.FromSeconds(d) : null,
                Thumbnail = Address(video.P("cover")) ?? Address(video.P("originCover")), Representations = reps
            });
        }
        finally { state?.Dispose(); }
    }

    private static Uri? Address(JsonElement? address) => Addresses(address).FirstOrDefault();

    private static (JsonDocument? Document, JsonElement? Item, int Status, string? Message, string? Layout)
        FindPlayerState(string html, string? videoId)
    {
        var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var tag in HtmlScanner.Scan(html))
        {
            if (tag.IsClosing || tag.Name != "script") continue;
            string? id = tag.Attr("id");
            if (id is "__UNIVERSAL_DATA_FOR_REHYDRATION__" or "SIGI_STATE" or "__NEXT_DATA__")
                scripts.TryAdd(id, tag.Body ?? string.Empty);
        }

        JsonElement? mismatched = null;
        string? mismatchedLayout = null;
        foreach (var (layout, id) in new[]
        {
            ("universal", "__UNIVERSAL_DATA_FOR_REHYDRATION__"),
            ("sigi", "SIGI_STATE"),
            ("next", "__NEXT_DATA__")
        })
        {
            if (!scripts.TryGetValue(id, out string? json) || JsonExt.TryParse(json) is not { } document) continue;
            var found = FindItem(document.RootElement, layout, videoId);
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
        if (U(address.Str()) is { } direct) { yield return direct; yield break; }
        foreach (var entry in (address.P("UrlList") ?? address.P("urlList")).Items())
            if (U(entry.Str()) is { } url) yield return url;
    }
}
