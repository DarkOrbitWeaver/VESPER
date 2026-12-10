using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Protocols.Dash;
using Vesper.MediaResolver.Utilities;

namespace Vesper.MediaResolver.Discovery;

internal sealed class PageMetadata
{
    public string? VerifiedPostId { get; set; }
    public string? Title { get; set; }
    public string? Description { get; set; }
    public Uri? Thumbnail { get; set; }
    public TimeSpan? Duration { get; set; }
    public List<MediaCandidate> Candidates { get; } = new();
    public List<MediaCandidate> ExactRecoveryCandidates { get; } = new();
    public List<Uri> Embeds { get; } = new();
    public List<SubtitleTrack> Subtitles { get; } = new();
}

/// <summary>
/// Finds media references in a page without executing anything: HTML5 video/audio/source/track, Open Graph and Twitter
/// player meta, schema.org JSON-LD, iframes, and manifest URLs inside script text (linear-time regex).
/// </summary>
internal static class PageScanner
{
    // NonBacktracking guarantees linear-time matching on hostile script text.
    // A bounded fallback for inline player configuration; do not scan structured
    // JSON feeds or treat an arbitrary URL key as a playable source.
    private static readonly Regex ScriptMediaRegex = new(
        @"https?://[^\s""'<>\\]+?\.(?:mp4|m4v|webm|mov|m4a|mp3|ogg|opus|flac|wav|m3u8|mpd)(?:\?[^\s""'<>\\]*)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex PlayerMediaKeyRegex = new(
        @"[""']?(?:file|video_url|videoUrl|hlsUrl|hls_url|dashUrl|dash_url|mp4Url|mp4_url|contentUrl|stream_url|streamUrl)[""']?\s*[:=]\s*[""']((?:https?:)?//[^""'\s<>]+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex ManifestRegex = new(
        @"https?://[^\s""'<>\\]+?\.(?:m3u8|mpd)(?:\?[^\s""'<>\\]*)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static PageMetadata Scan(string html, Uri pageUrl, int maxCandidates, string? requiredProgram = null) => new State(pageUrl, maxCandidates, requiredProgram).Run(html);

    private sealed class State
    {
        private readonly PageMetadata _meta = new();
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly Uri _page;
        private readonly int _max;
        private Uri _base;
        private string? _ldTitle;
        private PageMetadata? _linkedMain;
        private bool _conflictingMain;
        private readonly PlayerConfigDiscovery _configs;
        private readonly string? _requiredProgram;
        private int _lazyBudget = 400;
        private readonly List<string> _scriptFallbacks = new();

        public State(Uri page, int max, string? requiredProgram)
        {
            _requiredProgram = requiredProgram;
            _configs = new PlayerConfigDiscovery(requiredProgram);
            _page = page;
            _base = page;
            _max = max;
        }

        private bool IncludeTag(string name, bool closing) => closing
            ? name is "video" or "audio"
            : name is "base" or "title" or "meta" or "video" or "audio" or "source" or "track" or "link" or "iframe" or "script"
                || (_lazyBudget > 0 && name is "div" or "a" or "span");

        public PageMetadata Run(string html)
        {
            string? docTitle = null;
            var metas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var ogVideos = new List<string>();
            var ogAudios = new List<string>();
            string? currentMedia = null;
            bool mutedLoop = false;

            foreach (var tag in HtmlScanner.ScanSelected(html, IncludeTag))
            {
                if (tag.IsClosing)
                {
                    if (tag.Name is "video" or "audio") currentMedia = null;
                    continue;
                }

                if (tag.Name is "div" or "a" or "span" && _lazyBudget-- > 0)
                    ScanLazyMedia(tag);
                switch (tag.Name)
                {
                    case "base":
                        _base = UrlUtil.Resolve(_page, tag.Attr("href")) ?? _base;
                        break;
                    case "title":
                        docTitle ??= Clean(tag.Body);
                        break;
                    case "meta":
                    {
                        string? key = tag.Attr("property") ?? tag.Attr("name") ?? tag.Attr("itemprop");
                        string? content = tag.Attr("content");
                        if (key is null) break;
                        if (key.Equals("contentURL", StringComparison.OrdinalIgnoreCase))
                            AddCandidate(content ?? tag.Attr("href"), tag.Attr("type"), null, null, null);
                        else if (key.Equals("embedURL", StringComparison.OrdinalIgnoreCase))
                            AddEmbed(content ?? tag.Attr("href"));
                        else if (key.Equals("thumbnailUrl", StringComparison.OrdinalIgnoreCase))
                            _meta.Thumbnail ??= UrlUtil.Resolve(_base, content);
                        else if (key.Equals("duration", StringComparison.OrdinalIgnoreCase) && _meta.Duration is null && content is not null)
                            _meta.Duration = DashParser.ParseIsoDuration(content);
                        if (content is null) break;
                        key = key.ToLowerInvariant();
                        if (key is "og:video" or "og:video:url" or "og:video:secure_url" or "twitter:player:stream") ogVideos.Add(content);
                        else if (key is "og:audio" or "og:audio:url" or "og:audio:secure_url") ogAudios.Add(content);
                        else metas.TryAdd(key, content);
                        break;
                    }
                    case "video":
                    case "audio":
                    {
                        currentMedia = tag.Name;
                        mutedLoop = tag.Name == "video" && tag.Attr("muted") is not null && tag.Attr("autoplay") is not null
                            && tag.Attr("loop") is not null && tag.Attr("controls") is null;
                        string? src = tag.Attr("src");
                        string? mime = tag.Name == "audio" ? "audio/*" : tag.Attr("type");
                        AddCandidate(src ?? tag.Attr("data-src") ?? tag.Attr("data-video-src")
                            ?? tag.Attr("data-hls") ?? tag.Attr("data-dash") ?? tag.Attr("data-mp4"),
                            mime, Dim(tag.Attr("width")), Dim(tag.Attr("height")), null, mutedLoop && src is not null);
                        if (string.IsNullOrWhiteSpace(src) && tag.Attr("data-setup") is { Length: > 2 and <= 8192 } setup)
                        {
                            using var config = JsonExt.TryParse(setup);
                            if (config is not null)
                                foreach (var source in config.RootElement.P("sources").Items().Take(6))
                                    AddCandidate(source.P("src").Str(), source.P("type").Str() ?? mime, null, null, null);
                        }
                        if (_meta.Thumbnail is null && tag.Attr("poster") is { } poster) _meta.Thumbnail = UrlUtil.Resolve(_base, poster);
                        break;
                    }
                    case "source" when currentMedia is not null:
                        AddCandidate(tag.Attr("src") ?? tag.Attr("data-src"), tag.Attr("type") ?? (currentMedia == "audio" ? "audio/*" : null),
                            Dim(tag.Attr("width")), Dim(tag.Attr("height")), tag.Attr("label") ?? tag.Attr("title"),
                            mutedLoop && tag.Attr("src") is not null);
                        break;
                    case "track":
                    {
                        string kind = (tag.Attr("kind") ?? "subtitles").ToLowerInvariant();
                        var u = UrlUtil.Resolve(_base, tag.Attr("src"));
                        if (u is not null && kind is "subtitles" or "captions" && _meta.Subtitles.Count < 32)
                            _meta.Subtitles.Add(new SubtitleTrack(u, TextUtil.NormalizeLang(tag.Attr("srclang")), tag.Attr("label"), UrlUtil.Extension(u) ?? "vtt"));
                        break;
                    }
                    case "link":
                        if ((tag.Attr("rel") ?? "").Split(' ').Contains("preload", StringComparer.OrdinalIgnoreCase)
                            && tag.Attr("as") is "video" or "audio")
                            AddCandidate(tag.Attr("href"), tag.Attr("type"), null, null, null);
                        break;
                    case "iframe":
                        AddEmbed(tag.Attr("src") ?? tag.Attr("data-src"));
                        break;
                    case "script":
                        HandleScript(tag);
                        break;
                }
            }

            if (_requiredProgram is not null)
            {
                // Do not allow page-wide metadata, embeds, scripts or an unrelated
                // neighbouring video to stand in for a failed exact post lookup.
                var exact = new PageMetadata
                {
                    Title = _configs.BestTitle, Thumbnail = _configs.BestThumbnail,
                    Duration = _configs.BestDurationSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null
                };
                exact.Candidates.AddRange(_configs.BestCandidates.Take(_max));
                exact.ExactRecoveryCandidates.AddRange(_configs.ExactRecoveryCandidates.Take(Math.Min(_max, 4)));
                if (exact.Candidates.Count > 0)
                {
                    exact.VerifiedPostId = _requiredProgram;
                    exact.Subtitles.AddRange(_configs.BestSubtitles);
                }
                return exact;
            }

            string? ogType = metas.GetValueOrDefault("og:video:type");
            foreach (var v in ogVideos)
            {
                if (ogType is not null && (ogType.Contains("html", StringComparison.OrdinalIgnoreCase) || ogType.Contains("flash", StringComparison.OrdinalIgnoreCase)))
                    AddEmbed(v);
                else
                    AddCandidate(v, ogType, Dim(metas.GetValueOrDefault("og:video:width")), Dim(metas.GetValueOrDefault("og:video:height")), null);
            }
            foreach (var a in ogAudios) AddCandidate(a, metas.GetValueOrDefault("og:audio:type") ?? "audio/*", null, null, null);

            if (_linkedMain is not null)
            {
                // Independent page declarations may describe a teaser, another program,
                // or a different delivery. Do not pool their addresses, tracks or titles.
                if (_conflictingMain || _linkedMain.Candidates.Count != 1 || _configs.HasEvidence && _configs.BestCandidates.Count == 0) return new PageMetadata();
                var selected = _linkedMain.Candidates[0].Url;
                return _meta.Candidates.Concat(_configs.BestCandidates).Any(c => c.Url != selected)
                    ? new PageMetadata() : _linkedMain;
            }

            if (_meta.Candidates.Count == 0)
            {
                foreach (MediaCandidate candidate in _configs.BestCandidates.Take(_max))
                    if (_seen.Add(candidate.Url.AbsoluteUri))
                        _meta.Candidates.Add(candidate);
                foreach (SubtitleTrack sub in _configs.BestSubtitles)
                    if (_meta.Subtitles.Count < 32 && !_meta.Subtitles.Any(s => s.Url == sub.Url))
                        _meta.Subtitles.Add(sub);
            }
            if (_meta.Candidates.Count == 0 && !_configs.HasEvidence
                && _scriptFallbacks.Distinct(StringComparer.Ordinal).Take(2).Count() == 1)
                AddCandidate(_scriptFallbacks[0], null, null, null, null);
            _meta.Title = Clean(_ldTitle) ?? Clean(_configs.BestTitle) ?? Clean(metas.GetValueOrDefault("og:title")) ?? Clean(metas.GetValueOrDefault("twitter:title")) ?? Clean(docTitle);
            _meta.Description ??= Clean(metas.GetValueOrDefault("og:description")) ?? Clean(metas.GetValueOrDefault("description"));
            _meta.Thumbnail ??= _configs.BestThumbnail ?? UrlUtil.Resolve(_base, metas.GetValueOrDefault("og:image") ?? metas.GetValueOrDefault("twitter:image"));
            if (_meta.Duration is null && _configs.BestDurationSeconds is { } cfgDuration)
                _meta.Duration = TimeSpan.FromSeconds(cfgDuration);
            return _meta;
        }

        private void ScanLazyMedia(HtmlTag tag)
        {
            foreach (string attribute in new[] { "data-video-src", "data-video", "data-mp4", "data-hls", "data-dash", "data-file" })
            {
                var uri = UrlUtil.Resolve(_base, tag.Attr(attribute));
                if (uri is null || MediaCandidate.Classify(uri, tag.Attr("type")) == CandidateKind.Unknown) continue;
                if (_scriptFallbacks.Count < 16) _scriptFallbacks.Add(uri.AbsoluteUri);
            }
        }

        private void HandleScript(HtmlTag tag)
        {
            string? body = tag.Body;
            if (string.IsNullOrWhiteSpace(body) || body.Length > 1_500_000) return;

            if ((tag.Attr("type") ?? "").Contains("ld+json", StringComparison.OrdinalIgnoreCase))
            {
                using var doc = JsonExt.TryParse(body);
                if (doc is not null && _requiredProgram is null) WalkLd(doc.RootElement, 0);
                return;
            }

            // JSON-only bootstrap data. No script evaluation, globals, API calls
            // or recursive crawling of URLs. A config must declare a source list
            // or an explicit video/audio source with a media type.
            string type = tag.Attr("type") ?? "";
            string id = tag.Attr("id") ?? "";
            bool explicitPlayer = id.Equals("player-config", StringComparison.OrdinalIgnoreCase)
                || id.Equals("video-config", StringComparison.OrdinalIgnoreCase)
                || id.Equals("playerConfig", StringComparison.OrdinalIgnoreCase);
            string? json = type.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || tag.Attr("data-sjs") is not null
                || id is "__NEXT_DATA__" or "__NUXT_DATA__" or "__UNIVERSAL_DATA_FOR_REHYDRATION__" or "SIGI_STATE" or "__INITIAL_STATE__" ? body : null;
            if (json is null)
            {
                string trimmed = body.Trim();
                foreach (string prefix in new[] { "window.playerConfig =", "window.videoConfig =", "window.__INITIAL_STATE__ =", "window.__PRELOADED_STATE__ =", "window.__DATA__ =", "const playerConfig =", "var playerConfig =" })
                    if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
                    { json = trimmed[prefix.Length..].Trim().TrimEnd(';'); explicitPlayer = prefix.Contains("Config", StringComparison.Ordinal); break; }
            }
            if (json is not null)
            {
                using var config = JsonExt.TryParse(json);
                if (config is not null) _configs.Scan(config.RootElement, _base, explicitPlayer);
                // Do not also regex-scan structured JSON: that would bypass the
                // single-player requirement and include ads/recommendations.
                return;
            }

            if (_scriptFallbacks.Count < 16 && string.IsNullOrWhiteSpace(tag.Attr("src")))
            {
                string cleaned = WebUtility.HtmlDecode(body.Replace("\\/", "/", StringComparison.Ordinal)
                    .Replace("\\u002F", "/", StringComparison.OrdinalIgnoreCase)
                    .Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase));
                foreach (var match in PlayerMediaKeyRegex.Matches(cleaned).Cast<Match>().Take(8))
                {
                    var uri = UrlUtil.Resolve(_base, match.Groups[1].Value);
                    if (uri is not null && _scriptFallbacks.Count < 16) _scriptFallbacks.Add(uri.AbsoluteUri);
                }
                foreach (var match in ScriptMediaRegex.Matches(cleaned).Cast<Match>().Take(8))
                    if (_scriptFallbacks.Count < 16) _scriptFallbacks.Add(match.Value);
            }

            if (body.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) || body.Contains(".mpd", StringComparison.OrdinalIgnoreCase))
            {
                string cleaned = body.Replace("\\/", "/", StringComparison.Ordinal)
                                     .Replace("\\u002F", "/", StringComparison.OrdinalIgnoreCase)
                                     .Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase);
                int taken = 0;
                foreach (Match m in ManifestRegex.Matches(cleaned))
                {
                    AddCandidate(m.Value, null, null, null, null);
                    if (++taken >= 6) break;
                }
            }
        }

        // A compact, local subset of schema.org, not JSON-LD expansion. When a
        // graph explicitly names the main entity, other VideoObjects are not
        // fallback sources. Never dereference a node ID or load a remote context.
        private bool ReadMainEntity(JsonElement root)
        {
            if (root.P("@graph") is not { ValueKind: JsonValueKind.Array } graph) return false;
            if (graph.GetArrayLength() > 50 || root.GetPropertyCount() > 16) { _linkedMain ??= new(); _conflictingMain = true; return true; }
            static bool Simple(JsonElement obj) => obj.ValueKind == JsonValueKind.Object && obj.GetPropertyCount() <= 32
                && obj.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == obj.GetPropertyCount();
            static string? LocalRef(JsonElement? obj) => obj is { ValueKind: JsonValueKind.Object } r && r.GetPropertyCount() == 1
                && r.P("@id").Str() is { Length: > 1 and <= 128 } id && id[0] == '#' ? id : null;

            var pages = graph.EnumerateArray().Where(n => n.P("@type").Str() == "WebPage" && n.P("mainEntity") is not null).ToArray();
            if (pages.Length == 0) return false;
            if (_linkedMain is not null) { _conflictingMain = true; return true; }
            _linkedMain = new PageMetadata();
            if (!Simple(root) || root.P("@context").Str()?.TrimEnd('/') is not ("https://schema.org" or "http://schema.org")
                || pages.Length != 1 || _base != _page || UrlUtil.TryAbsolute(pages[0].P("@id").Str()) is not { } canonical
                || canonical.AbsoluteUri != UrlUtil.WithoutFragment(_page).AbsoluteUri) return true;
            var nodes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var node in graph.EnumerateArray())
            {
                if (!Simple(node) || node.P("@context") is not null || node.P("@graph") is not null) return true;
                if (node.P("@id").Str() is { } key && (key.Length > 4096 || !nodes.TryAdd(key, node))) return true;
            }
            if (LocalRef(pages[0].P("mainEntity")) is not { } main || !nodes.TryGetValue(main, out var media)
                || media.P("@type").Str() is not ("VideoObject" or "AudioObject")) return true;
            var delivery = media;
            if (media.P("encoding") is { } encoding)
            {
                if (media.P("contentUrl") is not null || LocalRef(encoding) is not { } id || id == main
                    || !nodes.TryGetValue(id, out delivery) || delivery.P("@type").Str() != "MediaObject"
                    || delivery.P("encoding") is not null) return true;
            }
            if (delivery.P("contentUrl") is not { ValueKind: JsonValueKind.String } source
                || UrlUtil.Resolve(_base, source.GetString()) is not { } url
                || PlayerConfigDiscovery.IsAdOrTrackingHost(url.Host)) return true;
            var mime = delivery.P("encodingFormat").Str();
            var kind = MediaCandidate.Classify(url, mime);
            if (kind == CandidateKind.Unknown) return true;
            _linkedMain.Candidates.Add(new MediaCandidate(UrlUtil.WithoutFragment(url), kind, mime,
                Dim(delivery.P("width").Str()), Dim(delivery.P("height").Str())));
            _linkedMain.Title = Clean(media.P("name").Str());
            if (media.P("duration").Str() is { } iso) _linkedMain.Duration = DashParser.ParseIsoDuration(iso);
            return true;
        }

        private void WalkLd(JsonElement e, int depth)
        {
            if (depth > 6) return;
            if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in e.EnumerateArray().Take(50)) WalkLd(x, depth + 1);
                return;
            }
            if (e.ValueKind != JsonValueKind.Object) return;

            if (ReadMainEntity(e)) return;
            if (e.P("@graph") is { } graph) WalkLd(graph, depth + 1);

            var typeEl = e.P("@type");
            IEnumerable<string?> types = typeEl is { ValueKind: JsonValueKind.Array }
                ? typeEl.Items().Select(t => t.Str())
                : new[] { typeEl.Str() };
            if (!types.Any(t => t is "VideoObject" or "AudioObject")) return;

            AddCandidate(e.P("contentUrl").Str(), e.P("encodingFormat").Str(), e.P("width").Int(), e.P("height").Int(), null);
            AddEmbed(e.P("embedUrl").Str());
            _ldTitle ??= e.P("name").Str();
            _meta.Description ??= e.P("description").Str();

            var thumb = e.P("thumbnailUrl");
            string? thumbStr = thumb is { ValueKind: JsonValueKind.Array } ? thumb.At(0).Str() : thumb.Str();
            if (thumbStr is null && thumb is { ValueKind: JsonValueKind.Object }) thumbStr = thumb.P("url").Str();
            if (thumbStr is not null) _meta.Thumbnail ??= UrlUtil.Resolve(_base, thumbStr);

            if (_meta.Duration is null && e.P("duration").Str() is { } iso) _meta.Duration = DashParser.ParseIsoDuration(iso);
        }

        private void AddCandidate(string? src, string? mime, int? w, int? h, string? label, bool mutedLoop = false)
        {
            if (_meta.Candidates.Count >= _max || string.IsNullOrWhiteSpace(src)) return;
            var u = UrlUtil.Resolve(_base, WebUtility.HtmlDecode(src));
            if (u is null) return;
            u = UrlUtil.WithoutFragment(u);
            if (!_seen.Add(u.AbsoluteUri)) return;
            string? cleanMime = string.IsNullOrWhiteSpace(mime) ? null : mime.Trim();
            _meta.Candidates.Add(new MediaCandidate(u, MediaCandidate.Classify(u, cleanMime), cleanMime, w, h, null, null, label, mutedLoop));
        }

        private void AddEmbed(string? src)
        {
            if (_meta.Embeds.Count >= 8) return;
            var u = UrlUtil.Resolve(_base, src);
            if (u is not null && !_meta.Embeds.Contains(u)) _meta.Embeds.Add(u);
        }

        private static int? Dim(string? s) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v is > 0 and <= 16384 ? v : null;

        private static string? Clean(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            string t = WebUtility.HtmlDecode(s).Trim();
            return t.Length == 0 ? null : TextUtil.Clip(t.Replace('\n', ' ').Replace('\r', ' '), 300);
        }
    }
}
