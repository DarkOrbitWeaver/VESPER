using System.Text.Json;
using Vesper.MediaResolver.Utilities;

namespace Vesper.MediaResolver.Models;

/// <summary>
/// Conservative delivery-family evidence. A known provider's media namespace
/// identifies one asset, not necessarily the post the user selected. Unknown
/// hosts and paths stay separate. No signed query is modified or reused.
/// </summary>
public static class BrowserAssetIdentity
{
    public static string? XVideo(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme != "https" || url.Host != "video.twimg.com"
            || !url.IsDefaultPort || url.UserInfo.Length != 0) return null;
        string[] parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4 || parts[0] is not ("ext_tw_video" or "amplify_video" or "tweet_video")
            || parts[1].Length is < 5 or > 24 || !parts[1].All(char.IsAsciiDigit)) return null;
        if (parts.Any(p => p.Contains('%'))) return null;
        return "x:" + parts[0] + ":" + parts[1];
    }

    public static bool IsXPost(Uri page)
    {
        if (!page.IsAbsoluteUri || page.Scheme != "https" || !page.IsDefaultPort
            || page.UserInfo.Length != 0
            || page.Host is not ("x.com" or "www.x.com" or "twitter.com" or "www.twitter.com" or "mobile.twitter.com")) return false;
        string[] p = page.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        int status = p.Length > 2 && p[0] == "i" && p[1] == "web" ? 2 : 1;
        return p.Length > status + 1 && p[status] == "status"
            && p[status + 1].Length is >= 5 and <= 24 && p[status + 1].All(char.IsAsciiDigit);
    }

    // A Meta asset ID identifies a delivery family, not the current player.
    public static string? MetaAsset(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0
            || !UrlUtil.HostIs(url, "cdninstagram.com", "fbcdn.net")) return null;
        string? encoded = null;
        foreach (string pair in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0 || !Uri.UnescapeDataString(pair[..eq]).Equals("efg", StringComparison.OrdinalIgnoreCase)) continue;
            if (encoded is not null || pair[..eq] != "efg") return null;
            encoded = Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        if (encoded is not { Length: >= 8 and <= 1026 } || encoded.TrimEnd('=').Length is < 8 or > 1024
            || encoded.Length - encoded.TrimEnd('=').Length > 2
            || !encoded.TrimEnd('=').All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '-' or '_')) return null;
        string padded = encoded.TrimEnd('=').Replace('-', '+').Replace('_', '/');
        if (padded.Length % 4 == 1) return null;
        padded = padded.PadRight((padded.Length + 3) / 4 * 4, '=');
        try
        {
            byte[] bytes = Convert.FromBase64String(padded);
            if (bytes.Contains((byte)'\\')) return null;
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var ids = doc.RootElement.EnumerateObject().Where(p => p.NameEquals("xpv_asset_id")).Take(2).ToArray();
            if (ids.Length != 1) return null;
            JsonElement value = ids[0].Value;
            string? id = value.ValueKind == JsonValueKind.String ? value.GetString()
                : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;
            return id is { Length: >= 5 and <= 32 } && id.All(char.IsAsciiDigit) ? "meta:" + id : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }

    public static bool IsMetaPage(Uri page) => page.IsAbsoluteUri && page.Scheme == "https"
        && page.IsDefaultPort && page.UserInfo.Length == 0 && UrlUtil.HostIs(page, "instagram.com", "facebook.com", "fb.watch");

    public static string? AssetKey(Uri url) => XVideo(url) ?? MetaAsset(url);

    public static bool CanGroup(Uri page, IEnumerable<Uri> urls)
    {
        bool x = IsXPost(page), meta = IsMetaPage(page);
        if (!x && !meta) return false;
        string? key = null;
        int count = 0;
        foreach (Uri url in urls)
        {
            string? candidate = x ? XVideo(url) : MetaAsset(url);
            if (++count > 5 || candidate is null || key is not null && candidate != key) return false;
            key = candidate;
        }
        return count >= 2;
    }
}
