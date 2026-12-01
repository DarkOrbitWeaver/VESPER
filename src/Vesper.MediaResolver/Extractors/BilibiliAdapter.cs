using System.Text.Json;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Formats;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Utilities;

namespace Vesper.MediaResolver.Extractors;

/// <summary>
/// Bilibili videos through the site's public web API (view + playurl, DASH). Guest access exposes the qualities the
/// site gives anonymous viewers; paid, region-locked and members-only videos return typed errors. Segments are plain
/// HTTP files that need the Bilibili Referer (carried in the request context).
/// </summary>
internal sealed class BilibiliAdapter : AdapterBase
{
    public static readonly AdapterDescriptor Descriptor = new(
        "bilibili", "Bilibili", Matches, svc => new BilibiliAdapter(svc),
        new AdapterCapabilities(
            Domains: ["bilibili.com", "b23.tv"],
            UrlPatterns: ["bilibili.com/video/BV{id}[?p=N]", "bilibili.com/video/av{aid}", "b23.tv/{code}"],
            SingleItem: true, Playlist: true, AudioOnly: true, Subtitles: false,
            Authentication: "None (guest qualities only)",
            KnownUnsupported: ["bangumi / cheese (paid) content", "live rooms", "login-only qualities", "subtitles (need login)"],
            Notes: "Multi-part videos expose their parts as a collection (CollectionIntent.CollectionOnly)."));

    public BilibiliAdapter(ResolverServices svc) : base(svc) { }

    private static bool Matches(Uri u) =>
        u.Host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase) || (UrlUtil.HostIs(u, "bilibili.com") && ParseVideo(u) is not null);

    public override bool CanHandle(Uri url) => Matches(url);

    internal static (string? Bvid, long? Aid)? ParseVideo(Uri u)
    {
        var segs = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int i = Array.IndexOf(segs, "video");
        if (i < 0 || i + 1 >= segs.Length) return null;
        string s = segs[i + 1];
        if (s.Length == 12 && s.StartsWith("BV", StringComparison.Ordinal) && s.All(char.IsAsciiLetterOrDigit)) return (s, null);
        if (s.Length > 2 && s[..2].Equals("av", StringComparison.OrdinalIgnoreCase) && long.TryParse(s[2..], out var aid)) return (null, aid);
        return null;
    }

    public override async Task<MediaDiscoveryResult> ResolveAsync(MediaDiscoveryRequest request, CancellationToken ct)
    {
        var pageUrl = request.Url;
        if (pageUrl.Host.Equals("b23.tv", StringComparison.OrdinalIgnoreCase))
            pageUrl = (await Http.ProbeAsync(pageUrl, null, ct).ConfigureAwait(false)).FinalUrl;

        var id = UrlUtil.HostIs(pageUrl, "bilibili.com") ? ParseVideo(pageUrl) : null;
        if (id is null) return Fail(MediaErrors.NotThisSite("Not a Bilibili video URL"));

        var ctx = request.AuthContext with
        {
            Referer = "https://www.bilibili.com/",
            Origin = "https://www.bilibili.com",
            UserAgent = request.AuthContext.UserAgent ?? YouTubeAdapter.DesktopUserAgent
        };
        string idQuery = id.Value.Bvid is { } bv ? $"bvid={bv}" : $"aid={id.Value.Aid}";

        // Prefer the watch document's declared program when available. Read JSON
        // as data, never execute page scripts or manufacture access tokens.
        var page = await Http.GetStringAsync(pageUrl, ctx, ct, Options.MaxPageBytes, "text/html,application/xhtml+xml;q=0.9").ConfigureAwait(false);
        if (page.StatusCode is 401 or 403 or 412 or 429)
        {
            request.GenericPageExhausted = true;
            return Fail(page.StatusCode == 412 ? MediaErrors.BrowserContext("Bilibili requires a valid browser session") with { HttpStatus = 412 } : MediaErrors.FromHttpStatus(page.StatusCode, page.FinalUrl));
        }
        if (page.IsSuccess && page.IsText) request.PageResponse = page;
        using var stateDoc = page.IsSuccess && page.IsText ? JsonBalanced.ExtractAfter(page.Content, "window.__INITIAL_STATE__") : null;
        var declared = stateDoc?.RootElement.P("videoData");
        bool MatchesVideo(JsonElement? value) => id.Value.Bvid is { } expected
            ? value.P("bvid").Str() == expected
            : value.P("aid").Long() == id.Value.Aid;
        if (declared is not null && !MatchesVideo(declared))
            return Fail(MediaErrors.SourceChanged("Bilibili watch state describes another video"));
        using var viewDoc = declared is null
            ? await GetJsonAsync(new Uri($"https://api.bilibili.com/x/web-interface/view?{idQuery}"), ctx, ct).ConfigureAwait(false) : null;
        var view = viewDoc?.RootElement;
        if (view is not null)
        {
            int code = view.P("code").Int() ?? -1;
            if (code != 0) return Fail(MapCode(code, view.P("message").Str(), "view"));
        }
        var data = declared ?? view.P("data");
        if (data is null || !MatchesVideo(data))
            return Fail(MediaErrors.SourceChanged("Bilibili metadata does not identify the requested video"));
        if (declared is not null && (ParseVideo(page.FinalUrl) is not { } finalId
            || !UrlUtil.HostIs(page.FinalUrl, "bilibili.com")
            || (finalId.Bvid is not null && finalId.Bvid != data.P("bvid").Str())
            || (finalId.Aid is not null && finalId.Aid != data.P("aid").Long())))
            return Fail(MediaErrors.SourceChanged("Bilibili watch document changed identity"));

        string bvid = data.P("bvid").Str() ?? id.Value.Bvid ?? "";
        if (bvid.Length != 12 || !bvid.StartsWith("BV", StringComparison.Ordinal) || !bvid.All(char.IsAsciiLetterOrDigit))
            return Fail(MediaErrors.SourceChanged("Bilibili metadata has no valid bvid"));
        string title = data.P("title").Str() ?? bvid;
        var pages = data.P("pages").Items().ToList();
        string? partNumber = UrlUtil.QueryValue(pageUrl, "p");
        int pageNo = 1;
        if (partNumber is not null && (!int.TryParse(partNumber, out pageNo) || pageNo < 1 || pageNo > Math.Max(1, pages.Count)))
            return Fail(MediaErrors.Unavailable("Requested Bilibili part does not exist"));
        long? cid = pages.Count >= pageNo ? pages[pageNo - 1].P("cid").Long() : data.P("cid").Long();
        if (cid is null) return Fail(MediaErrors.SourceChanged("Bilibili view response has no cid"));

        // Multi-part videos: collection on request, otherwise the single selected part plus a hint.
        if (pages.Count > 1 && request.Options.CollectionIntent == CollectionIntent.CollectionOnly)
        {
            var entries = pages.Take(request.Options.MaxCollectionItems).Select((p, i) => new CollectionEntry
            {
                MediaId = $"{bvid}_p{p.P("page").Int() ?? i + 1}",
                Url = new Uri($"https://www.bilibili.com/video/{bvid}?p={p.P("page").Int() ?? i + 1}"),
                Title = p.P("part").Str(),
                Duration = TextUtil.Seconds(p.P("duration").Dbl()),
                Index = i
            }).ToList();
            return MediaDiscoveryResult.FromCollection(new MediaCollection
            {
                SourceUrl = request.Url, Provider = "bilibili", CollectionId = bvid, Title = title, Kind = CollectionKind.Playlist,
                TotalCount = pages.Count, Entries = entries, IsComplete = entries.Count == pages.Count
            });
        }

        using var embeddedDoc = declared is not null ? JsonBalanced.ExtractAfter(page.Content, "window.__playinfo__") : null;
        var embedded = embeddedDoc?.RootElement;
        var embeddedData = embedded.P("data");
        var embeddedCid = embeddedData.P("cid").Long() ?? embedded.P("cid").Long();
        // The first part is named by videoData.cid; later parts need an
        // explicit selected CID. Never reuse the first part's playinfo for p=2.
        bool embeddedPart = embeddedCid is { } actualCid ? actualCid == cid
            : pageNo == 1 && data.P("cid").Long() == cid;
        bool useEmbedded = embedded.P("code").Int() == 0 && embeddedPart
            && (embeddedData.P("dash") is not null || embeddedData.P("durl") is not null)
            && (embeddedData.P("bvid").Str() is not { } playBvid || playBvid == bvid)
            && (embeddedData.P("aid").Long() is not { } playAid || playAid == data.P("aid").Long());
        // A declared player failure is not permission to override its access decision.
        if (embedded.P("code").Int() is { } embeddedCode && embeddedCode != 0)
            return Fail(MapCode(embeddedCode, embedded.P("message").Str(), "playinfo"));
        using var playDoc = useEmbedded ? null
            : await GetJsonAsync(new Uri($"https://api.bilibili.com/x/player/playurl?bvid={bvid}&cid={cid}&fnval=4048&fourk=1"), ctx, ct).ConfigureAwait(false);
        var play = playDoc?.RootElement ?? embedded!.Value;
        int pcode = play.P("code").Int() ?? -1;
        if (pcode != 0) return Fail(MapCode(pcode, play.P("message").Str(), "playurl"));
        var pdata = play.P("data");

        // The API may return a different part after a stale watch selection.
        // Validate any explicit identity before accepting its media URLs.
        if (pdata.P("cid").Long() is { } playCid && playCid != cid
            || pdata.P("bvid").Str() is { } returnedBvid && returnedBvid != bvid
            || pdata.P("aid").Long() is { } returnedAid && returnedAid != data.P("aid").Long())
            return Fail(MediaErrors.SourceChanged("Bilibili playurl describes another video or part"));

        var reps = new List<MediaRepresentation>();
        var backupUrls = new Dictionary<string, List<Uri>>(StringComparer.Ordinal);
        var dash = pdata.P("dash");
        int idx = 0;
        if (dash is not null)
        {
            List<Uri> Backups(JsonElement item) =>
                (item.P("backupUrl") ?? item.P("backup_url")).Items()
                .Select(entry => U(entry.Str()))
                .Where(u => u is not null).Select(u => u!).ToList();

            foreach (var v in dash.P("video").Items())
            {
                var url = U(v.P("baseUrl").Str() ?? v.P("base_url").Str());
                if (url is null) continue;
                int qn = v.P("id").Int() ?? 0;
                string? codecs = v.P("codecs").Str();
                CodecInfo.Split(codecs, out var vc, out _, out var hdr0);
                string repId = $"bili-v-{qn}-{vc ?? "x"}-{idx++}";
                backupUrls[repId] = Backups(v);
                reps.Add(new MediaRepresentation
                {
                    Id = repId,
                    Url = url,
                    Protocol = StreamProtocol.Http,
                    Content = StreamContent.VideoOnly,
                    Container = "mp4",
                    VideoCodec = vc,
                    RawCodecs = codecs,
                    Width = v.P("width").Int(),
                    Height = v.P("height").Int(),
                    FrameRate = v.P("frameRate").Dbl() is > 0 and var fps ? fps : null,
                    Hdr = qn == 125 ? HdrKind.Hdr10 : qn == 126 ? HdrKind.DolbyVision : hdr0,
                    BitrateKbps = v.P("bandwidth").Int() is { } bw ? bw / 1000 : null,
                    ExpiresAt = ExpiryParser.FromUrl(url),
                    Context = ctx
                });
            }
            foreach (var a in dash.P("audio").Items())
            {
                var url = U(a.P("baseUrl").Str() ?? a.P("base_url").Str());
                if (url is null) continue;
                string? codecs = a.P("codecs").Str();
                string repId = $"bili-a-{a.P("id").Int() ?? 0}-{idx++}";
                backupUrls[repId] = Backups(a);
                reps.Add(new MediaRepresentation
                {
                    Id = repId,
                    Url = url,
                    Protocol = StreamProtocol.Http,
                    Content = StreamContent.AudioOnly,
                    Container = "m4a",
                    AudioCodec = CodecInfo.NormalizeAudio(codecs),
                    RawCodecs = codecs,
                    BitrateKbps = a.P("bandwidth").Int() is { } bw ? bw / 1000 : null,
                    ExpiresAt = ExpiryParser.FromUrl(url),
                    Context = ctx
                });
            }
        }
        else
        {
            var durl = pdata.P("durl").Items().ToList();
            if (durl.Count > 1)
                return Fail(MediaErrors.UnsupportedManifest("Legacy multi-part FLV delivery is not supported"));
            if (durl.Count == 1 && U(durl[0].P("url").Str()) is { } single)
            {
                string fmt = (pdata.P("format").Str() ?? "").ToLowerInvariant();
                reps.Add(new MediaRepresentation
                {
                    Id = "bili-legacy",
                    Url = single,
                    Protocol = StreamProtocol.Http,
                    Content = StreamContent.VideoAndAudio,
                    Container = fmt.StartsWith("flv") ? "flv" : "mp4",
                    FileSize = durl[0].P("size").Long(),
                    ExpiresAt = ExpiryParser.FromUrl(single),
                    Context = ctx
                });
            }
        }

        if (reps.Count == 0)
            return Fail(MediaErrors.NoMedia("Bilibili playurl returned no streams for guest access", browserMayHelp: true));

        if (dash is not null)
        {
            // Probe the best audio choices and video qualities with bounded 0-0 range requests.
            int budget = Math.Clamp(Options.MaxCandidatesPerPage, 0, 12);
            int[] candidates = reps.Select((representation, index) => (representation, index))
                .Where(pair => pair.representation.Content == StreamContent.AudioOnly)
                .OrderByDescending(pair => pair.representation.BitrateKbps).Take(Math.Min(3, budget))
                .Concat(reps.Select((representation, index) => (representation, index))
                    .Where(pair => pair.representation.Content == StreamContent.VideoOnly)
                    .OrderByDescending(pair => pair.representation.Height)
                    .ThenByDescending(pair => pair.representation.BitrateKbps))
                .Take(budget).Select(pair => pair.index).ToArray();

            var checkedTracks = await Task.WhenAll(candidates.Select(async index =>
                (Index: index, Track: await VerifyTrackAsync(reps[index], backupUrls.GetValueOrDefault(reps[index].Id), ct).ConfigureAwait(false)))).ConfigureAwait(false);
            // A declared quality is not executable when every supplied mirror
                // fails its own probe. Keep only the reachable members of the bounded wave.
            var verified = checkedTracks.Where(t => t.Track is not null).Select(t => t.Track!).ToList();
            if (!verified.Any(t => t.HasVideo) || !verified.Any(t => t.HasAudio))
                return Fail(MediaErrors.NoMedia("Bilibili did not provide a reachable video and audio pair.", browserMayHelp: true));
            reps = verified;
        }

        var item = new MediaItem
        {
            SourceUrl = request.Url,
            Provider = "bilibili",
            MediaId = pages.Count > 1 ? $"{bvid}_p{pageNo}" : bvid,
            Title = pages.Count > 1 && pages[pageNo - 1].P("part").Str() is { Length: > 0 } part ? $"{title} - {part}" : title,
            Description = data.P("desc").Str(),
            Uploader = data.P("owner").P("name").Str(),
            Duration = TextUtil.Seconds(pages.Count >= pageNo ? pages[pageNo - 1].P("duration").Dbl() : data.P("duration").Dbl()),
            Thumbnail = U(data.P("pic").Str()),
            Representations = reps,
            Related = pages.Count > 1
                ? new CollectionHint(CollectionKind.Playlist, bvid, new Uri($"https://www.bilibili.com/video/{bvid}"), false, title)
                : null
        };
        return MediaDiscoveryResult.FromItem(item);
    }

    private async Task<MediaRepresentation?> VerifyTrackAsync(MediaRepresentation track, IReadOnlyList<Uri>? backups, CancellationToken ct)
    {
        IEnumerable<Uri> mirrors = backups is { Count: > 0 } ? [track.Url, .. backups] : [track.Url];
        foreach (Uri mirror in mirrors.Distinct().Take(4))
        {
            try
            {
                ProbeResult probe = await Http.ProbeGetAsync(mirror, track.Context, ct).ConfigureAwait(false);
                if (probe.StatusCode is 429 or 451) throw new MediaResolverException(MediaErrors.FromHttpStatus(probe.StatusCode, mirror));
                if (!probe.IsSuccess || probe.ContentLength is not > 0
                    || probe.ContentType is not { } mime
                    || !(mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
                        || mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                        || mime.Equals("application/mp4", StringComparison.OrdinalIgnoreCase)
                        || mime.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))) continue;
                // Reachability and byte extent do not establish a resumable
                // identity without a strong validator.
                if (probe.StrongETag is not { } tag || probe.StatusCode != 206)
                    return track with { Url = mirror, FileSize = probe.ContentLength,
                        ExpiresAt = ExpiryParser.FromUrl(mirror) ?? track.ExpiresAt };

                string resourceHash = Hash(probe.FinalUrl.AbsoluteUri);
                string identity = "http-v1:" + Hash(resourceHash + "|" + tag + "|" +
                    probe.ContentLength.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return track with
                {
                    Url = mirror,
                    FileSize = probe.ContentLength,
                    ResourceETag = tag,
                    ResourceUrlSha256 = resourceHash,
                    ContentIdentity = identity,
                    ExpiresAt = ExpiryParser.FromUrl(mirror) ?? track.ExpiresAt
                };
            }
            catch (MediaResolverException ex) when (ex.Error.Code is not (MediaErrorCode.RateLimited
                or MediaErrorCode.RegionRestricted or MediaErrorCode.BlockedBySecurityPolicy or MediaErrorCode.DrmProtected))
            {
                // A refused mirror must try backup CDNs before leaving the track unverified.
            }
        }
        return null;
    }

    private static string Hash(string value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(value)));

    private static MediaError MapCode(int code, string? message, string stage)
    {
        string diag = $"Bilibili {stage} code {code}: {TextUtil.Clip(message, 120)}";
        return code switch
        {
            -404 or 62002 or 62004 or 62012 => MediaErrors.Unavailable(diag),
            -403 or 87007 or 87008 => MediaErrors.LoginRequired(diag),
            -10403 => MediaErrors.Region(diag),
            -412 or -799 or -352 => MediaErrors.RateLimited(diag),
            _ => MediaErrors.SourceChanged(diag)
        };
    }
}
