using System.Text.Json;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Utilities;

namespace Vesper.MediaResolver.Discovery;

// Public embed pages can publish a smaller, exact player configuration even
// when the normal public post contains only metadata. Never use private APIs,
// borrowed credentials, or an unbound feed record.
internal static class PublicMetaEmbed
{
    internal sealed record Target(string Id, Uri Embed, bool Instagram);

    internal static Target? Find(Uri requested, HttpTextResponse? page)
    {
        if (page is not { IsSuccess: true, IsText: true } || !TryPost(requested, out string id, out bool instagram)
            || !TryPost(page.FinalUrl, out string finalId, out bool finalInstagram)
            || id != finalId || instagram != finalInstagram) return null;
        if (HasRefusal(page.Content)) return null;

        // An exact canonical link is independent evidence of the requested
        // public post. No fallback from a generic login or unavailable page.
        foreach (HtmlTag tag in HtmlScanner.Scan(page.Content))
        {
            if (tag.Name != "link" || !string.Equals(tag.Attr("rel"), "canonical", StringComparison.OrdinalIgnoreCase)
                || UrlUtil.TryAbsolute(tag.Attr("href")) is not { } canonical
                || !TryPost(canonical, out string canonicalId, out bool canonicalInstagram, out string canonicalKind)
                || canonicalId != id || canonicalInstagram != instagram) continue;
            string instagramEmbedKind = canonicalKind == "reels" ? "reel" : canonicalKind;
            Uri embed = instagram
                ? new Uri($"https://www.instagram.com/{instagramEmbedKind}/{canonicalId}/embed/")
                : new Uri("https://www.facebook.com/plugins/video.php?href=" +
                    Uri.EscapeDataString(requested.GetLeftPart(UriPartial.Path)));
            return new(id, embed, instagram);
        }
        return null;
    }

    // The user can paste a public plugin URL directly, not only arrive here
    // through the normal post's canonical link.
    internal static bool IsFacebookPlugin(Uri uri) => uri.IdnHost is "www.facebook.com" or "facebook.com"
        && uri.AbsolutePath == "/plugins/video.php";

    internal static Target? DirectTarget(Uri uri)
    {
        if (!IsFacebookPlugin(uri) || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || UrlUtil.TryAbsolute(UrlUtil.QueryValue(uri, "href")) is not { } post
            || !TryPost(post, out string id, out bool instagram) || instagram) return null;
        return new(id, uri, false);
    }

    internal static bool HasRefusal(string html)
    {
        foreach (string key in new[] { "\"login_required\"", "\"challenge_required\"", "\"is_private\"", "\"copyright_blocked\"" })
        {
            int position = 0;
            while ((position = html.IndexOf(key, position, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                position += key.Length;
                var tail = html.AsSpan(position).TrimStart();
                if (tail.StartsWith(":") && tail[1..].TrimStart().StartsWith("true", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    internal static bool SameEmbed(Target target, Uri response) =>
        response.Scheme == "https" && response.IsDefaultPort && response.UserInfo.Length == 0
        && response.IdnHost == target.Embed.IdnHost && response.AbsolutePath == target.Embed.AbsolutePath
        && (target.Instagram || response.Query == target.Embed.Query);

    internal static (List<MediaCandidate> Candidates, bool Refused) Read(Target target, string html)
    {
        if (HasRefusal(html)) return ([], true);
        List<MediaCandidate>? selected = null;
        int scripts = 0, visited = 0;
        foreach (HtmlTag tag in HtmlScanner.Scan(html))
        {
            if (tag.Name != "script" || tag.Body is not { Length: > 0 and <= 1_500_000 } body
                || !body.Contains(target.Instagram ? "\"contextJSON\"" : "\"videoData\"", StringComparison.Ordinal)) continue;
            if (++scripts > 4) return ([], false);
            int marker = body.IndexOf("s.handle(", StringComparison.Ordinal);
            if (marker >= 0 && body.IndexOf("s.handle(", marker + 9, StringComparison.Ordinal) >= 0) return ([], false);
            using var document = marker >= 0 ? JsonBalanced.ExtractAfter(body, "s.handle(", 1_500_000)
                : tag.Attr("data-sjs") is not null || tag.Attr("type") == "application/json" ? JsonExt.TryParse(body) : null;
            if (document is null) return ([], false);
            var nodes = new Stack<JsonElement>();
            nodes.Push(document.RootElement);
            while (nodes.Count > 0)
            {
                if (++visited > 60_000) return ([], false);
                var node = nodes.Pop();
                if (node.ValueKind == JsonValueKind.Object)
                {
                    if (target.Instagram && node.P("contextJSON").Str() is { Length: > 0 and <= 500_000 } json)
                    {
                        using var nested = JsonExt.TryParse(json);
                        if (nested is not null)
                        {
                            var root = nested.RootElement;
                            var context = root.P("context");
                            var media = root.P("gql_data").P("shortcode_media");
                            if (context.P("shortcode").Str() == target.Id && media.P("shortcode").Str() == target.Id)
                            {
                                if (context.P("copyright_blocked").Bool() == true || media.P("is_private").Bool() == true)
                                    return ([], true);
                                if (context.P("copyright_blocked").Bool() == false && media.P("is_video").Bool() == true)
                                {
                                    List<MediaCandidate> found = [];
                                    Add(found, media.P("video_url").Str());
                                    if (!Merge(ref selected, found)) return ([], false);
                                }
                            }
                        }
                    }
                    else if (!target.Instagram && node.P("video_id").Str() == target.Id
                        && node.P("videoData") is { ValueKind: JsonValueKind.Array } data)
                    {
                        if (data.GetArrayLength() != 1) return ([], false);
                        var media = data[0];
                        if (media.P("video_id").Str() != target.Id) return ([], false);
                        if (media.P("is_drm").Bool() == true) return ([], true);
                        if (media.P("is_live_stream").Bool() != false || media.P("is_hls").Bool() != false) return ([], false);
                        List<MediaCandidate> found = [];
                        Add(found, media.P("sd_src").Str());
                        Add(found, media.P("hd_src").Str());
                        if (!Merge(ref selected, found)) return ([], false);
                    }
                    foreach (var property in node.EnumerateObject())
                        if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) nodes.Push(property.Value);
                }
                else if (node.ValueKind == JsonValueKind.Array)
                    foreach (var child in node.EnumerateArray())
                        if (child.ValueKind is JsonValueKind.Object or JsonValueKind.Array) nodes.Push(child);
            }
        }
        return (selected ?? [], false);
    }

    private static bool Merge(ref List<MediaCandidate>? selected, List<MediaCandidate> found)
    {
        if (found.Count == 0) return true;
        if (selected is null) { selected = found; return true; }
        return selected.Select(c => c.Url).ToHashSet().SetEquals(found.Select(c => c.Url));
    }

    private static void Add(List<MediaCandidate> candidates, string? value)
    {
        if (UrlUtil.TryAbsolute(value) is not { Scheme: "https", IsDefaultPort: true } uri
            || uri.UserInfo.Length != 0 || !UrlUtil.HostIs(uri, "cdninstagram.com", "fbcdn.net")
            || candidates.Any(c => c.Url == uri)) return;
        candidates.Add(new MediaCandidate(uri, CandidateKind.Direct, "video/mp4"));
    }

    private static bool TryPost(Uri uri, out string id, out bool instagram) =>
        TryPost(uri, out id, out instagram, out _);

    private static bool TryPost(Uri uri, out string id, out bool instagram, out string kind)
    {
        id = "";
        kind = "";
        instagram = uri.IdnHost is "www.instagram.com" or "instagram.com";
        if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0
            || !instagram && uri.IdnHost is not ("www.facebook.com" or "facebook.com")) return false;
        string[] path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (!instagram && uri.AbsolutePath.TrimEnd('/') is "/watch" or "/video.php" or "/video/video.php" or "/video/embed")
        {
            string? v = UrlUtil.QueryValue(uri, "v") ?? UrlUtil.QueryValue(uri, "video_id");
            if (v is not { Length: >= 5 and <= 32 } || !v.All(char.IsAsciiDigit)) return false;
            id = v;
            kind = "watch";
            return true;
        }
        // Facebook video links can include a descriptive title before the
        // numeric ID. The rest of the embed path still requires an exact match.
        if (!instagram && path.Length == 4 && path[1] == "videos" && path[2].Length is > 0 and <= 160
            && path[2].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            kind = "videos";
        else
        {
            if (path.Length is < 2 or > 3) return false;
            kind = path[^2];
        }
        string value = path[^1];
        if (instagram)
        {
            if (kind is not ("p" or "reel" or "reels" or "tv") || value.Length is < 2 or > 64
                || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return false;
        }
        else if (kind is not ("videos" or "reel") || value.Length is < 5 or > 32 || !value.All(char.IsAsciiDigit)) return false;
        id = value;
        return true;
    }
}
