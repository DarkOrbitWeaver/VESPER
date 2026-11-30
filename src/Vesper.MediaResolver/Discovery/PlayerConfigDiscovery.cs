using System.Text.Json;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Utilities;

namespace Vesper.MediaResolver.Discovery;

/// <summary>
/// Universal, site-agnostic hydration JSON &amp; player-config graph extractor.
/// Walks arbitrary SPA state trees (__NEXT_DATA__, __NUXT_DATA__, Apollo, Relay, Redux, inline player configs)
/// in linear O(N) time with target-URL slug/ID affinity scoring so unseen sites and multi-item hydration payloads
/// resolve cleanly without site-specific adapters.
/// </summary>
internal sealed class PlayerConfigDiscovery
{
    private const int MaxDepth = 18;
    private const int MaxSourcesPerGroup = 24;
    private const int MaxGroups = 32;
    private int _remaining = 32_768;
    private bool _incomplete;
    private int _unresolvedAffinity;
    private readonly string? _requiredProgram;

    internal PlayerConfigDiscovery(string? requiredProgram = null) => _requiredProgram = requiredProgram;

    private sealed record ScoredGroup(List<MediaCandidate> Candidates, int Affinity, string? Title, double? DurationSeconds, Uri? Thumbnail, List<SubtitleTrack> Subtitles, double Strength = 0, IReadOnlyList<MediaCandidate>? Recovery = null);
    private const int MaxProposalGroups = 8;
    // Structural proposals for unfamiliar spellings. Separate from _groups so they can never create a tie with,
    // or outrank, a vocabulary group; they are consulted only when the vocabulary found nothing.
    private readonly List<ScoredGroup> _proposals = new();
    private bool _proposalOverflow;
    private readonly List<ScoredGroup> _groups = [];

    internal bool HasEvidence => _groups.Count > 0 || _proposals.Count > 0 || _proposalOverflow || _incomplete || _unresolvedAffinity > 0;

    internal string? BestTitle => PickBestGroup()?.Title;
    internal double? BestDurationSeconds => PickBestGroup()?.DurationSeconds;
    internal Uri? BestThumbnail => PickBestGroup()?.Thumbnail;
    internal IReadOnlyList<SubtitleTrack> BestSubtitles => PickBestGroup()?.Subtitles ?? [];

    internal IReadOnlyList<MediaCandidate> BestCandidates => PickBestGroup()?.Candidates ?? [];
    internal IReadOnlyList<MediaCandidate> ExactRecoveryCandidates => _requiredProgram is null ? [] : PickBestGroup()?.Recovery ?? [];
    internal IReadOnlyList<MediaCandidate> UniqueGroup => BestCandidates;

    private ScoredGroup? PickBestGroup()
    {
        if (_incomplete) return null;
        List<ScoredGroup> groups = _groups.Count > 0 ? _groups : _proposalOverflow ? [] : _proposals;
        if (groups.Count == 0) return null;
        // Exact-program recovery cannot guess between two different matched items.
        if (_requiredProgram is not null) return groups.Count == 1 ? groups[0] : null;
        var ordered = groups.OrderByDescending(group => group.Affinity).ThenByDescending(group => group.Strength).ToArray();
        if (_unresolvedAffinity > 0 && ordered[0].Affinity <= _unresolvedAffinity) return null;
        // Structural plausibility orders proposals; it cannot decide between distinct programs.
        return ordered.Length == 1 || ordered[0].Affinity > ordered[1].Affinity ? ordered[0] : null;
    }

    private static HashSet<string> ExtractPageTokens(Uri pageUri)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string seg in pageUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            string decoded = Uri.UnescapeDataString(seg);
            if (decoded.Length is >= 5 and <= 80 && !IsGenericPathSegment(decoded))
                tokens.Add(decoded);
        }
        if (!string.IsNullOrEmpty(pageUri.Query))
        {
            foreach (string pair in pageUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0 || eq + 1 >= pair.Length) continue;
                string key = pair[..eq].ToLowerInvariant();
                string val = Uri.UnescapeDataString(pair[(eq + 1)..]);
                if (key is "v" or "id" or "video" or "video_id" or "clip" or "bvid" or "aid" or "shortcode" or "item_id"
                    && val.Length is >= 4 and <= 80)
                    tokens.Add(val);
            }
        }
        return tokens;
    }

    private static bool IsGenericPathSegment(string value) =>
        value.ToLowerInvariant() is "watch" or "video" or "videos" or "reel" or "reels" or "shorts" or "embed"
            or "player" or "status" or "posts" or "post" or "comments" or "media" or "stream" or "episodes" or "episode";

    internal static string? ExactProgramId(Uri page)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        void Add(string value)
        {
            if (value.Length is >= 4 and <= 80 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                ids.Add(value);
        }
        string[] path = page.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (path.Length >= 2 && path[^2].ToLowerInvariant() is
            "video" or "watch" or "reel" or "reels" or "p" or "tv" or "status" or "post" or "shorts" or "embed")
            Add(Uri.UnescapeDataString(path[^1]));
        if (path.Length >= 3 && path[^3] == "embed" && path[^2] == "v2")
            Add(Uri.UnescapeDataString(path[^1]));
        foreach (string pair in page.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0 && pair[..eq].ToLowerInvariant() is "v" or "video_id" or "id" or "item_id" or "shortcode")
                Add(Uri.UnescapeDataString(pair[(eq + 1)..]));
        }
        return ids.Count == 1 ? ids.Single() : null;
    }

    internal void Scan(JsonElement root, Uri baseUri, bool explicitPlayer = false)
    {
        HashSet<string> pageTokens = ExtractPageTokens(baseUri);
        Walk(root, baseUri, pageTokens, depth: 0, inPlayerContext: explicitPlayer, inheritedAffinity: 0);
    }

    private void Walk(JsonElement node, Uri baseUri, HashSet<string> pageTokens, int depth, bool inPlayerContext, int inheritedAffinity, bool inheritedExact = false)
    {
        if (_groups.Count >= MaxGroups || depth > MaxDepth || --_remaining <= 0)
        {
            _incomplete = true;
            return;
        }

        if (node.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement item in node.EnumerateArray())
            {
                if ((++idx > 64 && _requiredProgram is null) || _remaining <= 0)
                {
                    _incomplete = true;
                    break;
                }
                Walk(item, baseUri, pageTokens, depth + 1, inPlayerContext, inheritedAffinity);
            }
            return;
        }

        if (node.ValueKind != JsonValueKind.Object) return;

        var props = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        int localAffinity = inheritedAffinity;
        string? title = null;
        double? duration = null;
        Uri? thumbnail = null;

        foreach (JsonProperty prop in node.EnumerateObject())
        {
            if (--_remaining <= 0) { _incomplete = true; return; }
            string norm = Normalize(prop.Name);
            if (norm.Length > 0 && !props.TryAdd(norm, prop.Value)
                && (DirectMediaKeys.Contains(norm) || StreamArrayKeys.Contains(norm) || ContextualMediaKeys.Contains(norm)
                    || WeakAddressKeys.Contains(norm) || norm is "src" or "url" or "file"
                    || _requiredProgram is not null && norm is "id" or "videoid" or "shortcode" or "awemeid" or "mediaid" or "clipid" or "postid" or "itemid")
                && props[norm].GetRawText() != prop.Value.GetRawText())
            {
                _incomplete = true;
                return;
            }

            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 and <= 300 } strVal)
            {
                if (norm is "id" or "videoid" or "shortcode" or "code" or "slug" or "awemeid" or "bvid" or "mediaid" or "clipid" or "postid" or "itemid")
                {
                    if (pageTokens.Contains(strVal)) localAffinity += 30;
                }
                else if (norm is "title" or "name" or "caption" or "desc")
                {
                    title ??= strVal;
                }
                else if (norm is "thumbnail" or "thumbnailurl" or "poster" or "cover" or "displayurl" or "pic")
                {
                    thumbnail ??= UrlUtil.Resolve(baseUri, strVal);
                }
            }
            else if (prop.Value.ValueKind == JsonValueKind.Number && norm is "id" or "videoid" or "mediaid" or "clipid" or "postid" or "itemid")
            {
                // Preserve exact decimal IDs, even beyond JavaScript's safe integer range.
                string id = prop.Value.GetRawText();
                if (id.Length is >= 4 and <= 80 && id.All(char.IsAsciiDigit) && pageTokens.Contains(id))
                    localAffinity += 30;
            }
            else if (prop.Value.ValueKind == JsonValueKind.Number && norm is "duration" or "videoduration" or "lengthseconds" or "durationms")
            {
                if (prop.Value.TryGetDouble(out double d) && double.IsFinite(d) && d > 0)
                    duration ??= norm == "durationms" ? d / 1000.0 : d;
            }
        }

        bool exact = inheritedExact;
        if (_requiredProgram is not null)
        {
            // Only exact ID fields in the actual structured response can bind
            // a program. URL affinity and a matching duration are not identity.
            var ids = props.Where(pair => pair.Key is "id" or "videoid" or "shortcode" or "awemeid"
                or "mediaid" or "clipid" or "postid" or "itemid")
                .Select(pair => pair.Value.ValueKind == JsonValueKind.String ? pair.Value.GetString()
                    : pair.Value.ValueKind == JsonValueKind.Number ? pair.Value.GetRawText() : null)
                .Where(value => !string.IsNullOrEmpty(value)).ToArray();
            if (ids.Length > 0) exact = ids.All(id => id == _requiredProgram);
        }

        List<(string Name, JsonElement Value)>? addresses = null;
        if (_requiredProgram is null || exact)
            foreach (JsonProperty prop in node.EnumerateObject())
            {
                bool address = prop.Value.ValueKind == JsonValueKind.String
                    ? prop.Value.GetString() is { Length: >= 8 and <= 4096 } text && text.Contains('/')
                    : prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() is > 0 and <= 8
                        && prop.Value[0].ValueKind == JsonValueKind.String;
                if (!address) continue;
                (addresses ??= []).Add((prop.Name, prop.Value));
                if (addresses.Count >= StructuralMediaFields.MaxFieldsPerObject) break;
            }
        var group = new List<MediaCandidate>();
        var subs = new List<SubtitleTrack>();

        // 1. Array-valued stream collections (sources, video_versions,progressive, dash/hls lists, formats, renditions)
        foreach (string listKey in StreamArrayKeys)
        {
            if (props.TryGetValue(listKey, out JsonElement list))
                ExtractStreamCollection(group, baseUri, list, listKey, duration);
        }

        // 2. Direct stream/manifest keys on player/video/media objects
        string? declaredMime = FirstString(props, "mimetype", "contenttype", "type", "encodingformat", "format");
        int? objWidth = Int(props, "width");
        int? objHeight = Int(props, "height");
        string? objLabel = FirstString(props, "label", "quality", "qualitylabel", "gearname");

        bool mediaContext = inPlayerContext || exact || IsMediaMime(declaredMime);
        foreach (string urlKey in mediaContext ? DirectMediaKeys.Concat(ContextualMediaKeys) : DirectMediaKeys)
        {
            if (!props.TryGetValue(urlKey, out JsonElement val)) continue;
            string? hint = HintMime(urlKey, declaredMime);
            if (val.ValueKind == JsonValueKind.String)
            {
                AddCandidate(group, baseUri, val.GetString(), hint, objWidth, objHeight, objLabel, duration);
            }
            else if (val.ValueKind == JsonValueKind.Object)
            {
                ExtractStreamObject(group, baseUri, val, urlKey, duration,
                    inheritedMime: hint, inheritedWidth: objWidth, inheritedHeight: objHeight, inheritedLabel: objLabel);
            }
        }

        // Generic "url" / "src" when accompanied by media MIME or explicit player context + dimensions/bitrate
        if ((inPlayerContext || IsMediaMime(declaredMime)) && FirstString(props, "src", "file", "url") is { } genericUrl)
        {
            if (IsMediaMime(declaredMime) || MediaCandidate.Classify(UrlUtil.Resolve(baseUri, genericUrl) ?? baseUri, declaredMime) != CandidateKind.Unknown)
                AddCandidate(group, baseUri, genericUrl, declaredMime, objWidth, objHeight, objLabel, duration);
        }
        if (group.Count == 0 && IsMediaMime(declaredMime))
            AddTypedAddress(group, baseUri, props, declaredMime, objWidth, objHeight, objLabel, duration);

        // 3. Subtitles / captions arrays
        foreach (string subKey in new[] { "subtitles", "captions", "tracks", "texttracks", "subtitleinfos" })
        {
            if (!props.TryGetValue(subKey, out JsonElement subList) || subList.ValueKind != JsonValueKind.Array) continue;
            foreach (JsonElement track in subList.EnumerateArray())
            {
                if (subs.Count >= 16 || track.ValueKind != JsonValueKind.Object) continue;
                var subProps = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var p in track.EnumerateObject()) subProps.TryAdd(Normalize(p.Name), p.Value);
                string? kind = FirstString(subProps, "kind", "type");
                if (kind is not null && kind.ToLowerInvariant() is not ("subtitles" or "captions" or "subtitle" or "caption" or "asr"))
                    continue;
                string? subUrlText = FirstString(subProps, "src", "url", "file", "vtturl", "webvtturl");
                if (UrlUtil.Resolve(baseUri, subUrlText) is { Scheme: "http" or "https" } subUri)
                {
                    string lang = TextUtil.NormalizeLang(FirstString(subProps, "srclang", "lang", "language", "languagecode", "locale"));
                    string? label = FirstString(subProps, "label", "name", "languagename");
                    string fmt = FirstString(subProps, "format") ?? UrlUtil.Extension(subUri) ?? "vtt";
                    subs.Add(new SubtitleTrack(subUri, lang, label, fmt));
                }
            }
        }

        // An explicitly matched program with an unusable declared source must
        // not silently fall back to an unrelated neighbouring program.
        ScoredGroup? alternative = null;
        if ((group.Count == 0 || _requiredProgram is not null && exact) && addresses is { Count: > 0 })
            alternative = ProposeStructural(addresses, props, baseUri, declaredMime, objWidth, objHeight, objLabel, duration,
                mediaContext, localAffinity, title, thumbnail, subs, group);
        if (group.Count == 0 && alternative is not null)
        {
            var urls = alternative.Candidates.Select(c => c.Url.AbsoluteUri).ToHashSet(StringComparer.Ordinal);
            if (!_proposals.Any(g => g.Candidates.Count == urls.Count && g.Candidates.All(c => urls.Contains(c.Url.AbsoluteUri))))
            {
                if (_proposals.Count >= MaxProposalGroups) _proposalOverflow = true;
                else _proposals.Add(alternative);
            }
        }
        if (_requiredProgram is null && group.Count == 0 && localAffinity > inheritedAffinity
            && (DirectMediaKeys.Any(props.ContainsKey) || StreamArrayKeys.Any(props.ContainsKey)
                || mediaContext && ContextualMediaKeys.Any(props.ContainsKey)
                || IsMediaMime(declaredMime) && WeakAddressKeys.Any(props.ContainsKey)))
            _unresolvedAffinity = Math.Max(_unresolvedAffinity, localAffinity);

        if (group.Count > 0 && (_requiredProgram is null || exact))
        {
            int score = localAffinity;
            var urlSet = group.Select(c => c.Url.AbsoluteUri).ToHashSet(StringComparer.Ordinal);
            int existingIdx = _groups.FindIndex(g => g.Candidates.Count == urlSet.Count && g.Candidates.All(c => urlSet.Contains(c.Url.AbsoluteUri)));
            if (existingIdx >= 0)
            {
                // Repeated declarations of the same primary source do not establish
                // that their unfamiliar sibling addresses are interchangeable.
                var existing = _groups[existingIdx];
                var common = existing.Recovery?.Where(c => alternative?.Candidates.Any(a => a.Url == c.Url) == true).ToArray();
                _groups[existingIdx] = score > existing.Affinity
                    ? new ScoredGroup(group, score, title ?? existing.Title, duration ?? existing.DurationSeconds, thumbnail ?? existing.Thumbnail, subs, Recovery: common)
                    : existing with { Recovery = common };
            }
            else
            {
                _groups.Add(new ScoredGroup(group, score, title, duration, thumbnail, subs, Recovery: alternative?.Candidates));
            }
        }

        foreach (JsonProperty prop in node.EnumerateObject())
        {
            if (prop.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) continue;
            string norm = Normalize(prop.Name);
            if (IsIgnoredBranch(norm) || StreamArrayKeys.Contains(norm) || DirectMediaKeys.Contains(norm)
                || mediaContext && ContextualMediaKeys.Contains(norm)) continue;
            bool childPlayer = inPlayerContext || IsPlayerKey(norm);
            int childAffinity = localAffinity + (pageTokens.Contains(prop.Name) ? 25 : 0);
            Walk(prop.Value, baseUri, pageTokens, depth + 1, childPlayer, childAffinity,
                exact && prop.Value.ValueKind == JsonValueKind.Object && IsPlayerKey(norm));
        }
    }

    // Source collections may be arrays, typed descriptors, or maps keyed by
    // representation roles. Arbitrary program-keyed maps are not an asset group.
    // Investigative fallback for unfamiliar spellings: bounded proposals scored from structure. Each still needs
    // CandidateProcessor verification; nothing here establishes a source or a program identity.
    private ScoredGroup? ProposeStructural(List<(string Name, JsonElement Value)> fields, Dictionary<string, JsonElement> props,
        Uri baseUri, string? declaredMime, int? width, int? height, string? label, double? duration, bool mediaContext,
        int affinity, string? title, Uri? thumbnail, List<SubtitleTrack> subs, IReadOnlyList<MediaCandidate> known)
    {
        bool descriptors = props.Keys.Any(StructuralMediaFields.IsDescriptor);
        string? typedMime = IsMediaMime(declaredMime) ? declaredMime : null;
        var proposals = new List<MediaCandidate>();
        double strength = 0;
        foreach ((string name, JsonElement value) in fields)
        {
            if (proposals.Count >= StructuralMediaFields.MaxProposalsPerObject) break;
            IReadOnlyList<string> words = StructuralMediaFields.Words(name);
            // Recovery must not turn a named preview, advertisement or related
            // clip into the full program just because it has media metadata.
            if (known.Count > 0 && words.Any(w => w is "preview" or "teaser" or "thumb" or "thumbnail" or "poster" or "ad" or "ads" or "advert" or "related" or "background")) continue;
            IEnumerable<string?> texts = value.ValueKind == JsonValueKind.String ? [value.GetString()]
                : value.EnumerateArray().Take(2).Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null);
            foreach (string? text in texts)
            {
                if (text is not { Length: >= 8 and <= 4096 }
                    || UrlUtil.Resolve(baseUri, CleanAddress(text)) is not { Scheme: "http" or "https" } uri
                    || known.Any(c => c.Url == uri)) continue;
                double score = StructuralMediaFields.Score(words, uri, typedMime, descriptors, mediaContext);
                bool shaped = MediaCandidate.Classify(uri, typedMime) != CandidateKind.Unknown;
                string? hint = typedMime ?? (shaped ? null : StructuralMediaFields.MimeHint(words));
                if (score < StructuralMediaFields.Threshold
                    || !shaped && (score < StructuralMediaFields.ExtensionlessThreshold || hint is null)) continue;
                int before = proposals.Count;
                AddCandidate(proposals, baseUri, text, hint, width, height, label, duration);
                if (proposals.Count > before) strength = Math.Max(strength, score);
                if (proposals.Count >= StructuralMediaFields.MaxProposalsPerObject) break;
            }
        }
        return proposals.Count == 0 ? null : new ScoredGroup(proposals, affinity, title, duration, thumbnail, subs, strength);
    }

    private static string CleanAddress(string value) => value.Replace("\\/", "/", StringComparison.Ordinal)
        .Replace("\\u002F", "/", StringComparison.OrdinalIgnoreCase).Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase);

    private void ExtractStreamCollection(List<MediaCandidate> group, Uri baseUri, JsonElement list, string parentKey, double? duration)
    {
        if (list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement entry in list.EnumerateArray())
            {
                if (group.Count >= MaxSourcesPerGroup) break;
                if (--_remaining <= 0) { _incomplete = true; return; }
                if (entry.ValueKind == JsonValueKind.String)
                    AddCandidate(group, baseUri, entry.GetString(), HintMime(parentKey, null), null, null, null, duration);
                else if (entry.ValueKind == JsonValueKind.Object)
                    ExtractStreamObject(group, baseUri, entry, parentKey, duration);
            }
            return;
        }
        if (list.ValueKind != JsonValueKind.Object) return;
        var entries = list.EnumerateObject().Take(MaxSourcesPerGroup + 1).ToArray();
        if (entries.Length == 0) return;
        if (entries.Length > MaxSourcesPerGroup && entries.Any(p => IsRepresentationKey(p.Name)))
        { _incomplete = true; return; }
        if (entries.All(p => IsRepresentationKey(p.Name)
            && (p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Object
                || p.Value.ValueKind == JsonValueKind.Array && StreamArrayKeys.Contains(Normalize(p.Name)))))
        {
            if (entries.Select(p => Normalize(p.Name)).Distinct(StringComparer.Ordinal).Count() != entries.Length)
            { _incomplete = true; return; }
            foreach (var entry in entries)
            {
                if (--_remaining <= 0) { _incomplete = true; return; }
                string key = Normalize(entry.Name);
                string? mime = RepresentationMime(entry.Name) ?? HintMime(key, HintMime(parentKey, null));
                if (entry.Value.ValueKind == JsonValueKind.Array)
                    ExtractStreamCollection(group, baseUri, entry.Value, key, duration);
                else if (entry.Value.ValueKind == JsonValueKind.String)
                    AddCandidate(group, baseUri, entry.Value.GetString(), mime, null, null, entry.Name, duration);
                else
                    ExtractStreamObject(group, baseUri, entry.Value, key, duration, inheritedMime: mime, inheritedLabel: entry.Name);
            }
        }
        else if (!entries.Any(p => IsRepresentationKey(p.Name)))
            ExtractStreamObject(group, baseUri, list, parentKey, duration);
    }

    // A media type can be the column name, not just a value in the row. Do not
    // interpret arbitrary keys or a mixed program/representation map as formats.
    private static string? RepresentationMime(string name) => name.Length <= 64 && name.Contains('/')
        && (Formats.CodecInfo.ContainerFromMime(name) is not null || name.ToLowerInvariant() is
            "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "application/dash+xml") ? name : null;

    private static bool IsRepresentationKey(string name) => RepresentationMime(name) is not null || IsQualityKey(Normalize(name));

    private static bool IsQualityKey(string key) =>
        key is "auto" or "original" or "low" or "medium" or "high" or "sd" or "hd" or "fhd" or "uhd"
            or "4k" or "8k" or "hls" or "dash" or "m3u8" or "mpd" or "mp4" or "webm" or "audio" or "video" or "progressive"
        || key.EndsWith('p') && int.TryParse(key.AsSpan(0, key.Length - 1), out int height) && height is >= 144 and <= 8640;

    // A novel address spelling is only a proposal inside a typed media
    // descriptor. Multiple different weak addresses do not establish a source.
    private static void AddTypedAddress(List<MediaCandidate> group, Uri baseUri, Dictionary<string, JsonElement> fields,
        string? mime, int? width, int? height, string? label, double? duration, long? bitrate = null)
    {
        if (fields.Keys.Any(key => DirectMediaKeys.Contains(key) || ContextualMediaKeys.Contains(key)
            || StreamArrayKeys.Contains(key) || key is "src" or "file" or "url" or "baseurl" or "urllist" or "urls" or "mirrors" or "backupurl"))
            return;
        var proposals = new List<MediaCandidate>();
        foreach (string key in WeakAddressKeys)
            if (fields.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String)
                AddCandidate(proposals, baseUri, value.GetString(), mime, width, height, label, duration, bitrate);
        if (proposals.Count == 1 && group.Count < MaxSourcesPerGroup && !group.Any(c => c.Url == proposals[0].Url))
            group.Add(proposals[0]);
    }

    // Specialist adapters commonly expose bitrate entries containing a nested
    // address object and URL mirrors. Teach that structure to the generic scanner.
    private void ExtractStreamObject(List<MediaCandidate> group, Uri baseUri, JsonElement obj, string parentKey, double? fallbackDuration,
        int depth = 0, string? inheritedMime = null, int? inheritedWidth = null, int? inheritedHeight = null,
        long? inheritedBitrate = null, string? inheritedLabel = null)
    {
        if (depth > 4 || group.Count >= MaxSourcesPerGroup) return;
        int startCount = group.Count;
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (--_remaining <= 0) { _incomplete = true; return; }
            string key = Normalize(p.Name);
            if (!fields.TryAdd(key, p.Value) && (DirectMediaKeys.Contains(key) || ContextualMediaKeys.Contains(key)
                || WeakAddressKeys.Contains(key) || key is "src" or "file" or "url" or "urllist" or "urls")
                && fields[key].GetRawText() != p.Value.GetRawText())
            { _incomplete = true; return; }
        }

        string? mime = HintMime(parentKey, FirstString(fields, "mimetype", "contenttype", "type", "encodingformat", "format") ?? inheritedMime);
        string? url = FirstString(fields, "src", "file", "url", "contenturl", "baseurl", "playurl", "hlsurl", "dashurl", "mp4url", "streamurl", "playbackurl");
        int? width = Int(fields, "width") ?? inheritedWidth;
        int? height = Int(fields, "height") ?? inheritedHeight;
        long? bitrate = Long(fields, "bitrate", "bandwidth", "tbr") ?? inheritedBitrate;
        string? label = FirstString(fields, "label", "quality", "qualitylabel", "gearname") ?? inheritedLabel;
        AddCandidate(group, baseUri, url, mime, width, height, label, fallbackDuration, bitrate);
        foreach (var (key, value) in fields)
        {
            if (key is "urllist" or "urls" or "mirrors" or "backupurl")
            {
                if (value.ValueKind != JsonValueKind.Array) continue;
                foreach (JsonElement mirror in value.EnumerateArray().Take(24))
                {
                    if (--_remaining <= 0) { _incomplete = true; return; }
                    if (mirror.ValueKind == JsonValueKind.String)
                        AddCandidate(group, baseUri, mirror.GetString(), mime, width, height, label, fallbackDuration, bitrate);
                }
            }
            else if (DirectMediaKeys.Contains(key) || ContextualMediaKeys.Contains(key)
                || key is "address" or "mediaaddress" or "playaddress" or "source" or "src" or "url" or "file")
            {
                if (value.ValueKind == JsonValueKind.Object)
                    ExtractStreamObject(group, baseUri, value, key, fallbackDuration, depth + 1, mime, width, height, bitrate, label);
                else if (value.ValueKind == JsonValueKind.String && (DirectMediaKeys.Contains(key) || ContextualMediaKeys.Contains(key)))
                    AddCandidate(group, baseUri, value.GetString(), HintMime(key, mime), width, height, label, fallbackDuration, bitrate);
            }
        }
        if (group.Count == startCount && IsMediaMime(mime))
        {
            AddTypedAddress(group, baseUri, fields, mime, width, height, label, fallbackDuration, bitrate);
            if (group.Count == startCount && obj.GetPropertyCount() == 2 && fields.Count == 2
                && mime is "application/vnd.apple.mpegurl" or "application/x-mpegurl" or "application/dash+xml")
                AddCandidate(group, baseUri, SelectedDelivery(fields), mime, width, height, label, fallbackDuration, bitrate);
        }
    }

    // Local equality join: a manifest descriptor names one member of its own
    // delivery table. Never enumerate addresses as alternatives or rewrite URLs.
    private string? SelectedDelivery(Dictionary<string, JsonElement> fields)
    {
        foreach (var (table, members) in fields)
        {
            if (table is not ("cdns" or "mirrors" or "edges") || members.ValueKind != JsonValueKind.Object) continue;
            if (members.GetPropertyCount() > MaxSourcesPerGroup) { _incomplete = true; return null; }
            var selector = fields.First(pair => pair.Key != table);
            string role = table[..^1];
            if (!(selector.Key is "default" or "active" or "selected" || selector.Key == "default" + role
                || selector.Key == "active" + role || selector.Key == "selected" + role)
                || selector.Value.ValueKind != JsonValueKind.String || selector.Value.GetString() is not { Length: > 0 and <= 80 } target)
                return null;
            JsonElement selected = default;
            foreach (var member in members.EnumerateObject())
            {
                if (--_remaining <= 0) { _incomplete = true; return null; }
                if (!member.NameEquals(target)) continue;
                if (selected.ValueKind != JsonValueKind.Undefined) return null;
                selected = member.Value;
            }
            if (selected.ValueKind == JsonValueKind.Object && selected.GetPropertyCount() == 1)
            {
                var field = selected.EnumerateObject().First();
                if (Normalize(field.Name) is not ("url" or "src" or "uri" or "href" or "file")) return null;
                selected = field.Value;
            }
            // A symbolic ID is not an invitation to construct a relative URL.
            if (selected.ValueKind == JsonValueKind.String && selected.GetString() is { Length: > 0 and <= 4096 } address
                && (address.StartsWith('/') || UrlUtil.TryAbsolute(address) is not null
                    || address.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) || address.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase)))
                return address;
        }
        return null;
    }

    private static void AddCandidate(List<MediaCandidate> group, Uri baseUri, string? value, string? mime, int? width, int? height,
        string? label, double? duration = null, long? bitrate = null)
    {
        if (group.Count >= MaxSourcesPerGroup || value is not { Length: > 0 and <= 4096 }) return;
        string cleaned = value.Replace("\\/", "/", StringComparison.Ordinal).Replace("\\u002F", "/", StringComparison.OrdinalIgnoreCase).Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase);
        Uri? uri = UrlUtil.Resolve(baseUri, cleaned);
        if (uri is null || uri.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(uri.UserInfo)) return;
        uri = UrlUtil.WithoutFragment(uri);
        if (IsAdOrTrackingHost(uri.Host)) return;
        CandidateKind kind = MediaCandidate.Classify(uri, mime);
        if (kind == CandidateKind.Unknown)
        {
            if (IsMediaMime(mime)) kind = CandidateKind.Direct;
            else return;
        }
        if (group.Any(c => c.Url == uri)) return;
        group.Add(new MediaCandidate(
            uri,
            kind,
            mime,
            width is > 0 and <= 16384 ? width : null,
            height is > 0 and <= 16384 ? height : null,
            bitrate is > 0 and < 10_000_000_000 ? bitrate : null,
            duration is > 0 and < 8_640_000 ? duration : null,
            label is { Length: > 0 } ? TextUtil.Clip(label, 120) : null));
    }

    internal static bool IsAdOrTrackingHost(string host)
    {
        string h = host.ToLowerInvariant();
        return h.Contains("doubleclick.") || h.Contains("googlesyndication.") || h.Contains("googleadservices.")
            || h.Contains("imasdk.googleapis.") || h.StartsWith("ads.") || h.Contains(".adnxs.");
    }

    private static string? HintMime(string key, string? declared) => key switch
    {
        "hls" or "hlsurl" or "hlsmanifesturl" or "m3u8" or "m3u8url" => "application/vnd.apple.mpegurl",
        "dash" or "dashurl" or "dashmanifesturl" or "mpd" or "mpdurl" => "application/dash+xml",
        "mp4" or "mp4url" or "videoversions" or "playaddr" or "downloadaddr" or "progressive" => declared ?? "video/mp4",
        "videourl" => declared ?? "video/*",
        "audiourl" or "audiosources" => declared ?? "audio/mp4",
        _ => declared
    };

    private static bool IsMediaMime(string? mime) =>
        mime is not null && (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)
            || mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            || mime.Contains("mpegurl", StringComparison.OrdinalIgnoreCase)
            || mime.Contains("dash+xml", StringComparison.OrdinalIgnoreCase));

    private static readonly string[] StreamArrayKeys =
    [
        "sources", "videosources", "audiosources", "videoversions", "progressive", "formats",
        "adaptiveformats", "renditions", "streams", "files", "bitrateinfo", "durl"
    ];

    private static readonly string[] DirectMediaKeys =
    [
        "contenturl", "videourl", "audiourl", "playbackurl", "streamurl", "manifesturl",
        "hlsurl", "hlsmanifesturl", "dashurl", "dashmanifesturl", "mp4url", "m3u8url", "mpdurl",
        "playaddr", "downloadaddr", "fallbackurl"
    ];

    private static readonly string[] ContextualMediaKeys =
        ["hls", "dash", "m3u8", "mpd", "mp4", "manifest", "masterplaylisturl", "playurl"];

    private static readonly string[] WeakAddressKeys =
        ["uri", "href", "location", "medialocator", "link", "source", "stream"];

    private static bool IsPlayerKey(string norm) => norm is
        "player" or "playerconfig" or "videoconfig" or "video" or "audio" or "media" or "playback"
        or "streamingdata" or "itemstruct" or "clip" or "episode" or "shortcodemedia" or "xdtshortcodemedia";

    private static bool IsIgnoredBranch(string norm) => norm is
        "comments" or "related" or "recommendations" or "suggested" or "ads" or "adbreaks" or "advertisements"
        or "translations" or "i18n" or "locales" or "stylesheets" or "analytics" or "telemetry";

    private static string? FirstString(Dictionary<string, JsonElement> fields, params string[] keys)
    {
        foreach (string key in keys)
            if (fields.TryGetValue(key, out JsonElement value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 } text) return text;
        return null;
    }

    private static int? Int(Dictionary<string, JsonElement> fields, string key) =>
        fields.TryGetValue(key, out JsonElement value) ? value.Int() : null;

    private static long? Long(Dictionary<string, JsonElement> fields, params string[] keys)
    {
        foreach (string key in keys)
            if (fields.TryGetValue(key, out JsonElement value) && value.Long() is { } l) return l;
        return null;
    }

    private static string Normalize(string key) => key.Length > 64 ? "" :
        key.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
}
