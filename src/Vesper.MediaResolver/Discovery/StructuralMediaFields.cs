using System.Text;
using Vesper.MediaResolver.Utilities;

namespace Vesper.MediaResolver.Discovery;

/// <summary>
/// Structural proposals for player configurations whose field names are outside the fixed vocabulary
/// (schema vesper.structural-field/1). A field is scored from the words in its name, the address's own shape,
/// sibling representation descriptors and player context. The weights are an authored baseline that an offline
/// fit on family-separated labels may replace; scores are ranking log-odds, not calibrated probabilities.
/// A proposal is a hypothesis only: it is consulted when the vocabulary found no group, it is bounded per object
/// and per page, and CandidateProcessor must verify it before it can become a representation.
/// </summary>
internal static class StructuralMediaFields
{
    internal const string Schema = "vesper.structural-field/1";
    internal const double Threshold = 3.0;
    internal const double ExtensionlessThreshold = 4.0;
    internal const double DecisiveMargin = 1.0;
    internal const int MaxFieldsPerObject = 48;
    internal const int MaxProposalsPerObject = 4;

    internal sealed record Weights(double Bias, double MediaWord, double AddressWord, double QualityWord, double NegativeWord,
        double MediaExtension, double DeclaredMedia, double Descriptor, double PlayerContext, double FragmentShape, double NonMediaShape);

    internal static readonly Weights Baseline = new(Bias: -1.0, MediaWord: 1.5, AddressWord: 1.0, QualityWord: 0.5,
        NegativeWord: -5.0, MediaExtension: 2.5, DeclaredMedia: 2.0, Descriptor: 1.0, PlayerContext: 1.0,
        FragmentShape: -4.0, NonMediaShape: -6.0);

    private static readonly HashSet<string> Media = new(StringComparer.Ordinal)
    {
        "video", "audio", "media", "play", "playable", "playback", "stream", "streaming", "hls", "dash", "m3u8", "mpd",
        "mp4", "webm", "m4a", "manifest", "playlist", "master", "progressive", "movie", "clip", "vod", "rendition", "variant", "download"
    };
    private static readonly HashSet<string> Address = new(StringComparer.Ordinal)
    { "url", "uri", "src", "href", "link", "addr", "address", "location", "file", "source", "path" };
    private static readonly HashSet<string> Quality = new(StringComparer.Ordinal)
    { "hd", "sd", "fhd", "uhd", "high", "low", "medium", "quality", "original", "bitrate", "best", "full" };
    private static readonly HashSet<string> Negative = new(StringComparer.Ordinal)
    {
        "thumb", "thumbnail", "thumbnails", "poster", "cover", "image", "images", "img", "picture", "pic", "avatar", "icon",
        "logo", "sprite", "storyboard", "caption", "captions", "subtitle", "subtitles", "vtt", "ad", "ads", "advert",
        "tracking", "tracker", "beacon", "pixel", "analytics", "share", "permalink", "canonical", "profile", "author",
        "owner", "user", "page", "web", "html", "embed", "iframe", "comment", "comments", "related", "og", "favicon",
        "banner", "background", "preview", "teaser", "hover", "blurred", "placeholder"
    };
    private static readonly string[] Fillers =
    [
        "browser", "native", "no", "rate", "limit", "ratelimit", "main", "fallback", "backup", "alt", "default", "list",
        "base", "raw", "direct", "cdn", "secure", "signed", "with", "sound", "muted", "loop", "gif", "animated", "story",
        "reel", "post", "item", "info", "data", "config", "player", "version", "versions", "format", "formats", "codec",
        "codecs", "type", "mime", "label", "id", "h264", "hevc", "av1", "vp9", "watermark", "watermarked", "content",
        "resource", "asset", "primary", "secondary", "dynamic", "mobile", "desktop", "app", "lowres", "highres"
    ];
    private static readonly string[] Lexicon = Media.Concat(Address).Concat(Quality).Concat(Negative).Concat(Fillers)
        .Distinct(StringComparer.Ordinal).OrderByDescending(word => word.Length).ThenBy(word => word, StringComparer.Ordinal).ToArray();
    private static readonly HashSet<string> Descriptors = new(StringComparer.Ordinal)
    {
        "width", "height", "bitrate", "bandwidth", "codecs", "codec", "fps", "framerate", "duration", "durationms",
        "resolution", "qualitylabel", "quality", "label", "videocodec", "audiocodec", "mimetype", "contenttype", "filesize", "size"
    };

    internal static bool IsDescriptor(string normalizedKey) => Descriptors.Contains(normalizedKey);

    /// <summary>Splits a field name at separators and camel case, then segments run-together words against a small lexicon.</summary>
    internal static IReadOnlyList<string> Words(string key)
    {
        var words = new List<string>(8);
        if (string.IsNullOrEmpty(key) || key.Length > 64) return words;
        var token = new StringBuilder(key.Length);
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (!char.IsAsciiLetterOrDigit(c)) { Segment(token, words); continue; }
            if (char.IsAsciiLetterUpper(c) && token.Length > 0 && !char.IsAsciiLetterUpper(key[i - 1])) Segment(token, words);
            token.Append(char.ToLowerInvariant(c));
        }
        Segment(token, words);
        return words;
    }

    internal static double Score(IReadOnlyList<string> words, Uri address, string? typedMime, bool descriptors, bool playerContext,
        Weights? weights = null)
    {
        Weights w = weights ?? Baseline;
        double score = w.Bias;
        if (words.Any(Negative.Contains)) score += w.NegativeWord;
        if (words.Any(Media.Contains)) score += w.MediaWord;
        if (words.Any(Address.Contains)) score += w.AddressWord;
        if (words.Any(Quality.Contains)) score += w.QualityWord;
        string? ext = UrlUtil.Extension(address)?.ToLowerInvariant();
        if (ext is "m4s" or "ts" or "cmfv" or "cmfa" or "key") score += w.FragmentShape;
        else if (ext is "m3u8" or "mpd" || ext is not null && MediaCandidate.MediaExtensions.Contains(ext)) score += w.MediaExtension;
        else if (ext is "jpg" or "jpeg" or "png" or "webp" or "gif" or "avif" or "svg" or "ico" or "bmp" or "vtt" or "srt"
            or "html" or "htm" or "js" or "css" or "json") score += w.NonMediaShape;
        if (typedMime is not null) score += w.DeclaredMedia;
        if (descriptors) score += w.Descriptor;
        if (playerContext) score += w.PlayerContext;
        return score;
    }

    /// <summary>A type hint for an extensionless proposal; null when the words do not say what the media is.</summary>
    internal static string? MimeHint(IReadOnlyList<string> words)
    {
        if (words.Contains("hls") || words.Contains("m3u8")) return "application/vnd.apple.mpegurl";
        if (words.Contains("dash") || words.Contains("mpd")) return "application/dash+xml";
        bool audio = words.Contains("audio");
        bool video = words.Any(word => word is "video" or "playable" or "playback" or "movie" or "clip" or "progressive"
            or "mp4" or "stream" or "streaming" or "vod");
        return video && !audio ? "video/*" : audio && !video ? "audio/*" : null;
    }

    private static void Segment(StringBuilder buffer, List<string> words)
    {
        if (buffer.Length == 0) return;
        string token = buffer.ToString();
        buffer.Clear();
        int i = 0, unknown = -1;
        bool known = false;
        while (i < token.Length && words.Count < 16)
        {
            string? match = MatchAt(token, i, known || i == 0);
            if (match is null) { if (unknown < 0) unknown = i; i++; known = false; continue; }
            if (unknown >= 0) { Residual(token[unknown..i], words); unknown = -1; }
            words.Add(match);
            i += match.Length;
            known = true;
        }
        if (unknown >= 0) Residual(token[unknown..], words);
    }

    private static string? MatchAt(string token, int i, bool afterKnown)
    {
        foreach (string word in Lexicon)
        {
            if (word.Length > token.Length - i || string.CompareOrdinal(token, i, word, 0, word.Length) != 0) continue;
            // Two-letter words need known neighbours, so "download" and "load" never yield "ad".
            if (word.Length <= 2 && (!afterKnown
                || i + word.Length != token.Length && MatchAt(token, i + word.Length, true) is not { Length: > 2 })) continue;
            return word;
        }
        return null;
    }

    private static void Residual(string residual, List<string> words)
    {
        if (residual.Length is >= 4 and <= 5 && residual[^1] == 'p' && residual[..^1].All(char.IsAsciiDigit)) words.Add("quality");
        else if (residual.Length <= 24) words.Add(residual);
    }
}
