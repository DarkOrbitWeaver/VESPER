using System.Buffers;
using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vesper.Shared;

namespace Vesper.Engine;

public sealed record BridgeItem(string Url, string? FileName, string Kind, string? Referer, string? UserAgent, string? Sha256,
    string? Cookie, string? Authorization, string? OriginalUrl = null,
    string? ReviewLabel = null, string? ReviewType = null, double? ReviewDurationSeconds = null,
    string? OriginalPageUrl = null);

public sealed record BridgeHostCredential(string Url, string Cookie);

public sealed record BridgeMediaHint(string Url, string? Kind, string? MimeType, bool MutedLoop = false,
    long? ObservedLength = null, string? ObservedETag = null, long? ObservedMinimumLength = null);

public sealed record BridgeRequest(string Id, string Type, string Mode, string? Url, IReadOnlyList<BridgeItem> Items,
    IReadOnlyList<BridgeMediaHint>? Candidates = null, string? PageTitle = null, bool ConfirmTransfer = false,
    Guid? MediaSession = null, int? FormatChoice = null, BrowserTransferProof? BrowserProof = null,
    string? TransferId = null, string? Operation = null, BrowserActivity? Activity = null,
    MediaTimeRange? Clip = null, BridgeItem? MediaAuth = null, string? AudioTrackId = null,
    IReadOnlyList<string>? SubtitleLanguages = null, bool IncludeAutoSubtitles = false,
    bool EmbedSubtitles = false, BrowserCompletedFile? CompletedFile = null, BrowserBodyRequest? BrowserBody = null,
    IReadOnlyList<string>? PlaybackFingerprints = null, IReadOnlyList<BridgeHostCredential>? HostCredentials = null,
    IReadOnlyList<BrowserDiagnostic>? Diagnostics = null, Guid? CaseId = null, Guid? AttemptId = null,
    double? ExpectedPlaybackDuration = null, IReadOnlyList<string>? PlaybackPayloadFingerprints = null,
    int? DiscoveryBudgetMs = null, bool ReviewCollection = false, bool FirstVerifiedFormat = false, bool SpeculativeMedia = false, Guid? DiscoveryOperation = null,
    Guid? RefreshSession = null, bool UrlOnly = false);

public sealed record BrowserDiagnostic(Guid Id, DateTimeOffset Utc, string Build, string Kind, string Code,
    string? Page, string? Resource, JsonElement Facts);

/// <param name="TransferReason">Why a Chrome handoff was not ready ("auth", "queued", "slow", ...). The extension turns it into plain words.</param>
public sealed record BridgeResult(string Url, string Status, string? JobId, string Message, bool? TransferReady = null,
    string? TransferReason = null, bool? Subtitle = null);

public sealed record BridgeResponse(int V, string Id, bool Ok, string Code, string Message,
    IReadOnlyList<BridgeResult>? Results = null, JsonElement? Data = null, string? AppVersion = null)
{
    public static BridgeResponse Fail(string id, string code, string message) => new(BridgeProtocol.Version, id, false, code, message);
    public static BridgeResponse Success(string id, string message = "", IReadOnlyList<BridgeResult>? results = null, JsonElement? data = null, string? version = null)
        => new(BridgeProtocol.Version, id, true, "ok", message, results, data, version);
}

/// <summary>
/// Chrome native-messaging framing and strict validation of everything the browser may ask for (Protocol v2).
/// Supports per-host CDN credentials, streaming &amp; dual-track browser-body muxing, and attachment-length transfer proofs.
/// </summary>
public static class BridgeProtocol
{
    public const int Version = SetupExitProtocol.Version;
    public const int MaxMessageBytes = SetupExitProtocol.MaxMessageBytes;
    public const int MaxItems = 50;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static string SerializeResponse(BridgeResponse response) => JsonSerializer.Serialize(response, BridgeResponseJson.Default.BridgeResponse);

    public static Task<string?> ReadFrameAsync(Stream stream, CancellationToken ct) => SetupExitProtocol.ReadFrameAsync(stream, ct);

    public static Task WriteFrameAsync(Stream stream, string json, CancellationToken ct) => SetupExitProtocol.WriteFrameAsync(stream, json, ct);

    public static bool TryParse(string json, out BridgeRequest request, out string error)
        => TryParseCore(json, default, materializeBody: true, out request, out error);

    // Relay validates the same contract but does not allocate decoded media bytes.
    // The desktop always reparses and materializes them before dispatch.
    internal static bool TryParseRelay(string json, out BridgeRequest request, out string error)
        => TryParseCore(json, default, materializeBody: false, out request, out error);

    internal static bool TryParse(ReadOnlyMemory<byte> utf8, out BridgeRequest request, out string error)
        => TryParseCore(null, utf8, materializeBody: true, out request, out error);

    internal static bool TryParseRelay(ReadOnlyMemory<byte> utf8, out BridgeRequest request, out string error)
        => TryParseCore(null, utf8, materializeBody: false, out request, out error);

    private static bool TryParseCore(string? json, ReadOnlyMemory<byte> utf8, bool materializeBody, out BridgeRequest request, out string error)
    {
        request = null!;
        error = "";
        if ((json?.Length ?? utf8.Length) > MaxMessageBytes) { error = "Message too large."; return false; }

        try
        {
            using JsonDocument doc = json is not null ? JsonDocument.Parse(json) : JsonDocument.Parse(utf8);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "Message must be an object."; return false; }
            if (!root.TryGetProperty("v", out JsonElement v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int version) || version != Version)
            { error = $"Unsupported protocol version (expected v{Version})."; return false; }

            string id = Str(root, "id") ?? "";
            if (!IsRequestId(id))
            { error = "Invalid request id."; return false; }

            string type = Str(root, "type") ?? "";
            if (type is not ("hello" or "capture-preflight" or "probe" or "submit" or "batch-review" or "media-picker" or "media-review-open" or "media-review-status" or "media-options" or "media-source-options" or "media-range-options" or "media-group-options" or "media-select" or "media-selection-status" or "media-session-promote" or "media-discovery-cancel"
                or "browser-submit" or "browser-capture" or "browser-transfer" or "browser-activity" or "browser-managed" or "browser-body" or "browser-diagnostics" or "torrent-add" or "browser-refresh"))
            { error = "Unknown request type."; return false; }

            Guid? caseId = null, attemptId = null;
            if (root.TryGetProperty("caseId", out var caseValue) || root.TryGetProperty("attemptId", out _))
            {
                if (type is "hello" or "capture-preflight" or "browser-diagnostics" || caseValue.ValueKind != JsonValueKind.String
                    || !Guid.TryParseExact(caseValue.GetString(), "D", out Guid c) || c == Guid.Empty
                    || !root.TryGetProperty("attemptId", out var attemptValue) || attemptValue.ValueKind != JsonValueKind.String
                    || !Guid.TryParseExact(attemptValue.GetString(), "D", out Guid a) || a == Guid.Empty)
                { error = "Invalid acquisition correlation."; return false; }
                caseId = c; attemptId = a;
            }

            Guid? refreshSession = null;
            if (root.TryGetProperty("refreshSession", out var refresh))
            {
                if (type is not ("browser-refresh" or "browser-capture" or "browser-submit")
                    || refresh.ValueKind != JsonValueKind.String
                    || !Guid.TryParseExact(refresh.GetString(), "D", out Guid token) || token == Guid.Empty)
                { error = "Invalid browser refresh session."; return false; }
                refreshSession = token;
            }
            if (type == "browser-refresh")
            {
                string? action = Str(root, "operation");
                if (refreshSession is null || action is not ("claim" or "status" or "cancel"))
                { error = "Invalid browser refresh operation."; return false; }
                request = new BridgeRequest(id, type, "ask", null, [], Operation: action, RefreshSession: refreshSession);
                return true;
            }

            if (type == "media-discovery-cancel")
            {
                if (!Guid.TryParseExact(Str(root, "operationId"), "D", out Guid discoveryOperation) || discoveryOperation == Guid.Empty)
                { error = "Invalid discovery operation."; return false; }
                request = new BridgeRequest(id, type, "ask", null, [], DiscoveryOperation: discoveryOperation);
                return true;
            }

            if (type == "media-session-promote")
            {
                if (!Guid.TryParseExact(Str(root, "mediaSession"), "N", out Guid session) || session == Guid.Empty)
                { error = "Invalid media session."; return false; }
                request = new BridgeRequest(id, type, "ask", null, [], MediaSession: session);
                return true;
            }

            if (type is "media-selection-status" or "media-review-status")
            {
                request = new BridgeRequest(id, type, "ask", null, [], CaseId: caseId, AttemptId: attemptId);
                return true;
            }

            if (type == "browser-diagnostics")
            {
                if (!TryBrowserDiagnostics(root, out List<BrowserDiagnostic> diagnostics))
                { error = "Invalid browser diagnostics."; return false; }
                request = new BridgeRequest(id, type, "ask", null, [], Diagnostics: diagnostics);
                return true;
            }

            if (type == "torrent-add")
            {
                string? address = Str(root, "url"), page = Str(root, "page");
                bool magnet = address is { Length: > 8 and <= 16384 } && address.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)
                    && !address.Any(char.IsControl);
                bool torrent = UrlPolicy.TryParse(address, out Uri target, out _) && (target.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)
                    || root.TryGetProperty("explicitMetadata", out var explicitMetadata) && explicitMetadata.ValueKind == JsonValueKind.True);
                if ((!magnet && !torrent) || !UrlPolicy.TryParse(page, out Uri source, out _))
                { error = "Invalid torrent link."; return false; }
                request = new BridgeRequest(id, type, "ask", address, [new BridgeItem(address!, null, "torrent", source.AbsoluteUri, null, null, null, null)]);
                return true;
            }

            string mode = Str(root, "mode") ?? "ask";
            if (mode is not ("ask" or "download" or "queue")) { error = "Unknown mode."; return false; }

            var items = new List<BridgeItem>();
            var hints = new List<BridgeMediaHint>();
            var hostCredentials = new List<BridgeHostCredential>();
            string? probeUrl = null;
            Guid? mediaSession = null;
            int? formatChoice = null;
            MediaTimeRange? clip = null;
            string? audioTrack = null;
            List<string>? subtitleLanguages = null;
            bool autoSubtitles = false;
            bool embedSubtitles = false;
            BrowserCompletedFile? completedFile = null;
            BrowserBodyRequest? browserBody = null;
            BridgeItem? mediaAuth = null;
            BrowserTransferProof? browserProof = null;
            BrowserActivity? activity = null;
            string? transferId = null, operation = null;
            bool mediaLookup = type is "media-picker" or "media-review-open" or "media-options" or "media-source-options" or "media-range-options" or "media-group-options";
            bool reviewCollection = false;
            if (root.TryGetProperty("reviewCollection", out var collectionReview))
            {
                if (type is not ("media-picker" or "media-review-open") || collectionReview.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                { error = "Invalid collection review intent."; return false; }
                reviewCollection = collectionReview.GetBoolean();
            }
            bool firstVerifiedFormat = false;
            if (root.TryGetProperty("firstVerifiedFormat", out var firstFormat))
            {
                if (type != "media-options" || firstFormat.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                { error = "Invalid first-format intent."; return false; }
                firstVerifiedFormat = firstFormat.GetBoolean();
            }
            bool speculativeMedia = false;
            if (root.TryGetProperty("speculativeMedia", out var speculative))
            {
                if (type is not ("media-options" or "media-source-options" or "media-range-options" or "media-group-options")
                    || speculative.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                { error = "Invalid speculative media intent."; return false; }
                speculativeMedia = speculative.GetBoolean();
            }
            int? discoveryBudgetMs = null;
            if (root.TryGetProperty("discoveryBudgetMs", out var budget))
            {
                if (type is not ("media-source-options" or "media-range-options" or "media-group-options")
                    || budget.ValueKind != JsonValueKind.Number || !budget.TryGetInt32(out int milliseconds)
                    || milliseconds is < 1 or > 42_000)
                { error = "Invalid source discovery budget."; return false; }
                discoveryBudgetMs = milliseconds;
            }
            double? expectedPlaybackDuration = null;
            if (root.TryGetProperty("expectedPlaybackDuration", out var expected))
            {
                if (type is not ("media-range-options" or "media-group-options")
                    || expected.ValueKind != JsonValueKind.Number || !expected.TryGetDouble(out double seconds)
                    || !double.IsFinite(seconds) || seconds <= 0 || seconds > 86400)
                { error = "Invalid playback duration hint."; return false; }
                expectedPlaybackDuration = seconds;
            }
            List<string>? playbackFingerprints = null;
            if (root.TryGetProperty("playbackFingerprints", out var playback))
            {
                if (!mediaLookup || playback.ValueKind != JsonValueKind.Array || playback.GetArrayLength() > 24)
                { error = "Invalid playback evidence."; return false; }
                playbackFingerprints = [];
                foreach (var entry in playback.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { Length: 64 } digest
                        || !digest.All(char.IsAsciiHexDigit))
                    { error = "Invalid playback fingerprint."; return false; }
                    if (!playbackFingerprints.Contains(digest, StringComparer.OrdinalIgnoreCase)) playbackFingerprints.Add(digest);
                }
            }
            List<string>? playbackPayloadFingerprints = null;
            if (root.TryGetProperty("playbackPayloadFingerprints", out var payload))
            {
                if (type is not ("media-source-options" or "media-range-options" or "media-group-options")
                    || payload.ValueKind != JsonValueKind.Array || payload.GetArrayLength() > 16)
                { error = "Invalid playback payload evidence."; return false; }
                playbackPayloadFingerprints = [];
                foreach (var entry in payload.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { Length: 64 } digest
                        || !digest.All(char.IsAsciiHexDigit))
                    { error = "Invalid playback payload fingerprint."; return false; }
                    if (!playbackPayloadFingerprints.Contains(digest, StringComparer.OrdinalIgnoreCase))
                        playbackPayloadFingerprints.Add(digest.ToLowerInvariant());
                }
            }
            bool browserSubmit = type is "browser-submit" or "browser-capture";
            if (type == "probe" || mediaLookup)
            {
                probeUrl = Str(root, "url");
                if (!UrlPolicy.TryParse(probeUrl, out _, out error)) return false;
                bool authorized = root.TryGetProperty("authorized", out var consent) && consent.ValueKind == JsonValueKind.True;
                if (mediaLookup && root.TryGetProperty("mediaAuth", out var auth))
                {
                    if (!authorized || !TryItem(auth, authorized, false, out mediaAuth, out error)
                        || mediaAuth is null || mediaAuth.Url != probeUrl || mediaAuth.Kind != "http")
                    { error = "Invalid media authorization context."; return false; }
                }
                if (mediaLookup && root.TryGetProperty("hostCredentials", out JsonElement hostCreds))
                {
                    if (!authorized || hostCreds.ValueKind != JsonValueKind.Array || hostCreds.GetArrayLength() > 16)
                    { error = "Invalid host credentials."; return false; }
                    foreach (JsonElement hc in hostCreds.EnumerateArray())
                    {
                        if (hc.ValueKind != JsonValueKind.Object) { error = "Invalid host credential item."; return false; }
                        string? rawCookie = Header(hc, "cookie", 8192);
                        if (!UrlPolicy.TryParse(Str(hc, "url"), out Uri scope, out _) || scope.Scheme != "https"
                            || scope.Query.Length != 0 || scope.Fragment.Length != 0 || rawCookie is null)
                        { error = "Invalid host credential value."; return false; }
                        string path = scope.GetLeftPart(UriPartial.Path);
                        if (hostCredentials.Any(entry => entry.Url == path))
                        { error = "Duplicate host credential scope."; return false; }
                        hostCredentials.Add(new BridgeHostCredential(path, rawCookie));
                    }
                }
                if (mediaLookup && root.TryGetProperty("candidates", out JsonElement candidates))
                {
                    if (candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() > 32)
                    { error = "At most 32 media hints are accepted."; return false; }
                    foreach (JsonElement hint in candidates.EnumerateArray())
                    {
                        if (hint.ValueKind != JsonValueKind.Object)
                        { error = "Each media hint must be an object."; return false; }
                        if (!UrlPolicy.TryParse(Str(hint, "url"), out Uri hintUrl, out error)) return false;
                        string? kind = Str(hint, "kind");
                        if (kind is not (null or "direct" or "hls" or "dash"))
                        { error = "Invalid media-hint type."; return false; }
                        string? mime = Str(hint, "mimeType");
                        if (mime is { Length: > 100 } || mime is not null && mime.Any(char.IsControl))
                        { error = "Invalid media-hint MIME type."; return false; }
                        bool mutedLoop = hint.TryGetProperty("mutedLoop", out var muted) && muted.ValueKind == JsonValueKind.True;
                        long? observedLength = null;
                        long? observedMinimumLength = null;
                        string? observedTag = Str(hint, "observedETag");
                        bool hasLength = hint.TryGetProperty("observedLength", out var size);
                        bool hasMinimum = hint.TryGetProperty("observedMinimumLength", out var minimum);
                        if (type == "media-range-options" || type == "media-group-options" && (observedTag is not null || hasLength || hasMinimum))
                        {
                            var extent = hasLength ? size : minimum;
                            if (kind != "direct" || hasLength == hasMinimum
                                || extent.ValueKind != JsonValueKind.Number || !extent.TryGetInt64(out long length)
                                || length is <= 0 or > 17_179_869_184)
                            { error = "A ranged media hint needs a positive total or minimum size."; return false; }
                            if (observedTag is not null && (observedTag.Length is <= 2 or > 256
                                || !System.Net.Http.Headers.EntityTagHeaderValue.TryParse(observedTag, out var tag)
                                || tag.Tag == "*"))
                            { error = "Invalid ranged media ETag."; return false; }
                            if (hasLength) observedLength = length;
                            else observedMinimumLength = length;
                        }
                        else if (observedTag is not null || hasLength || hasMinimum)
                        { error = "Ranged media evidence requires the exact range command."; return false; }
                        hints.Add(new BridgeMediaHint(hintUrl.AbsoluteUri, kind, mime, mutedLoop, observedLength, observedTag, observedMinimumLength));
                    }
                }
                if (type is ("media-source-options" or "media-range-options") && hints.Count != 1)
                { error = "Checking a media source requires exactly one hint."; return false; }
                if (type == "media-group-options" && hints.Count is < 2 or > 5)
                { error = "Checking a media group requires two to five hints."; return false; }
            }
            else if (type == "media-select")
            {
                if (mode == "ask" || !Guid.TryParseExact(Str(root, "mediaSession"), "N", out Guid session)
                    || !root.TryGetProperty("formatChoice", out var choice) || choice.ValueKind != JsonValueKind.Number
                    || !choice.TryGetInt32(out int index) || index is < 0 or >= 64)
                { error = "Invalid media selection."; return false; }
                audioTrack = Str(root, "audioTrack");
                if (audioTrack is { Length: > 256 } || audioTrack?.Any(char.IsControl) == true)
                { error = "Invalid audio track."; return false; }
                if (root.TryGetProperty("subtitles", out var subtitles))
                {
                    if (subtitles.ValueKind != JsonValueKind.Array || subtitles.GetArrayLength() > 25)
                    { error = "Invalid subtitle selection."; return false; }
                    subtitleLanguages = [];
                    foreach (var language in subtitles.EnumerateArray())
                    {
                        if (language.ValueKind != JsonValueKind.String || language.GetString() is not { Length: > 0 and <= 35 } tag
                            || tag.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
                        { error = "Invalid subtitle language."; return false; }
                        if (!subtitleLanguages.Contains(tag)) subtitleLanguages.Add(tag);
                    }
                }
                autoSubtitles = root.TryGetProperty("includeAutoSubtitles", out var auto) && auto.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("embedSubtitles", out var embed))
                {
                    if (embed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    { error = "Invalid subtitle embedding preference."; return false; }
                    embedSubtitles = embed.ValueKind == JsonValueKind.True;
                }
                if (embedSubtitles && subtitleLanguages is not { Count: > 0 })
                { error = "Choose at least one subtitle language before embedding."; return false; }
                mediaSession = session;
                formatChoice = index;
                if (root.TryGetProperty("range", out JsonElement range) && range.ValueKind != JsonValueKind.Null)
                {
                    if (range.ValueKind != JsonValueKind.Object
                        || !range.TryGetProperty("start", out JsonElement startValue) || startValue.ValueKind != JsonValueKind.Number
                        || !range.TryGetProperty("end", out JsonElement endValue) || endValue.ValueKind != JsonValueKind.Number
                        || !startValue.TryGetDouble(out double start) || !endValue.TryGetDouble(out double end)
                        || !double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end <= start || end > 31_536_000)
                    { error = "Invalid time range."; return false; }
                    clip = new MediaTimeRange(start, end);
                }
            }
            else if (type is "submit" or "batch-review" || browserSubmit)
            {
                if (!root.TryGetProperty("items", out JsonElement array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is 0 or > MaxItems)
                { error = $"Provide between 1 and {MaxItems} items."; return false; }
                bool authorized = root.TryGetProperty("authorized", out JsonElement a) && a.ValueKind == JsonValueKind.True;
                if (type == "browser-capture" && authorized)
                { error = "Unsigned capture cannot send credentials."; return false; }

                foreach (JsonElement element in array.EnumerateArray())
                {
                    if (!TryItem(element, authorized, browserSubmit, out BridgeItem? item, out error)) return false;
                    if (type == "browser-capture" && (element.TryGetProperty("cookie", out _) || element.TryGetProperty("authorization", out _)))
                    { error = "Unsigned capture cannot send credentials."; return false; }
                    if (type == "batch-review")
                    {
                        double? duration = element.TryGetProperty("reviewDurationSeconds", out var seconds)
                            && seconds.ValueKind == JsonValueKind.Number && seconds.TryGetDouble(out double value)
                            && value is > 0 and <= 31_536_000 ? value : null;
                        item = item! with { ReviewLabel = Header(element, "reviewLabel", 200),
                            ReviewType = Header(element, "reviewType", 32), ReviewDurationSeconds = duration };
                    }
                    items.Add(item!);
                }
                if (browserSubmit)
                {
                    if (items is not [{ Kind: "http" }] || !root.TryGetProperty("browserProof", out JsonElement proof)
                        || proof.ValueKind != JsonValueKind.Object
                        || !TryLength(proof, "length", out long? length))
                    { error = "Invalid browser download proof."; return false; }
                    bool? attachment = proof.TryGetProperty("attachment", out JsonElement disposition)
                        && disposition.ValueKind is JsonValueKind.True or JsonValueKind.False ? disposition.GetBoolean() : null;
                    bool? acceptsRanges = proof.TryGetProperty("acceptsRanges", out JsonElement rangesProp)
                        && rangesProp.ValueKind is JsonValueKind.True or JsonValueKind.False ? rangesProp.GetBoolean() : null;
                    browserProof = new BrowserTransferProof(length, Str(proof, "etag"), Str(proof, "contentType"),
                        LastModified: Str(proof, "lastModified"), FileName: Str(proof, "fileName"),
                        Attachment: attachment, Basis: Str(proof, "basis"), AcceptsRanges: acceptsRanges,
                        AllowDeferredQueue: type == "browser-capture" && proof.TryGetProperty("allowDeferredQueue", out var defer)
                            && defer.ValueKind == JsonValueKind.True,
                        ChromeNameHint: Header(proof, "chromeNameHint", 255) is { } hint && !hint.Contains('/') && !hint.Contains('\\')
                            ? hint : null);
                    if (!browserProof.IsValid)
                    { error = "Invalid browser download proof."; return false; }
                }
            }
            else if (type == "browser-body")
            {
                if (!TryBrowserBody(root, materializeBody, out browserBody))
                { error = "Invalid browser body transfer."; return false; }
            }
            else if (type == "browser-transfer")
            {
                transferId = Str(root, "transferId");
                operation = Str(root, "operation");
                if (!IsRequestId(transferId) || operation is not ("accept" or "abandon" or "status" or "watch"))
                { error = "Invalid browser transfer."; return false; }
            }
            else if (type == "browser-activity")
            {
                operation = Str(root, "operation");
                if (operation is not ("connect" or "watch") || !TryBrowserActivity(root, out activity))
                { error = "Invalid Chrome download activity."; return false; }
            }
            else if (type == "browser-managed")
            {
                operation = Str(root, "operation");
                if (operation is "connect" or "watch")
                {
                    if (!TryBrowserActivity(root, managed: true, out activity))
                    { error = "Invalid managed Chrome download activity."; return false; }
                }
                else if (operation == "complete")
                {
                    string? profile = Str(root, "profile"), downloadId = Str(root, "downloadId");
                    string? path = Str(root, "path");
                    if (!TryProfile(profile) || !IsManagedDownloadId(downloadId, profile!)
                        || path is not { Length: > 0 and <= 4096 } || path.Any(char.IsControl)
                        || !TryLength(root, "length", out long? completedLength) || completedLength is null
                        || !TryBrowserHosts(root, out IReadOnlyList<string> hosts) || hosts.Count == 0)
                    { error = "Invalid completed managed download."; return false; }
                    completedFile = new BrowserCompletedFile(profile!, downloadId!, path, completedLength.Value, hosts);
                }
                else
                { error = "Invalid managed Chrome download operation."; return false; }
            }
            bool confirmTransfer = browserSubmit || type == "submit" && items.Count == 1
                && root.TryGetProperty("confirmTransfer", out JsonElement confirm) && confirm.ValueKind == JsonValueKind.True;
            string? pageTitle = mediaLookup && Str(root, "pageTitle") is { Length: <= 300 } title ? title : null;
            bool urlOnly = false;
            if (root.TryGetProperty("urlOnly", out var urlOnlyValue))
            {
                // The address-bar fallback is the ordinary desktop URL lookup, without browser hints.
                if (type != "media-options" || urlOnlyValue.ValueKind != JsonValueKind.True
                    || pageTitle is not null || hints.Count != 0 || mediaAuth is not null || hostCredentials.Count != 0
                    || playbackFingerprints is not null || firstVerifiedFormat || speculativeMedia)
                { error = "Invalid URL-only media lookup."; return false; }
                urlOnly = true;
            }
            request = new BridgeRequest(id, type, mode, probeUrl, items, hints, pageTitle,
                confirmTransfer, mediaSession, formatChoice, browserProof, transferId, operation, activity, clip, mediaAuth,
                audioTrack, subtitleLanguages, autoSubtitles, embedSubtitles, completedFile, browserBody, playbackFingerprints,
                hostCredentials.Count > 0 ? hostCredentials : null, CaseId: caseId, AttemptId: attemptId,
                ExpectedPlaybackDuration: expectedPlaybackDuration, PlaybackPayloadFingerprints: playbackPayloadFingerprints,
                DiscoveryBudgetMs: discoveryBudgetMs, ReviewCollection: reviewCollection, FirstVerifiedFormat: firstVerifiedFormat, SpeculativeMedia: speculativeMedia,
                RefreshSession: refreshSession, UrlOnly: urlOnly);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            error = "Malformed message.";
            return false;
        }
    }

    private static bool TryBrowserBody(JsonElement root, bool materializeBody, out BrowserBodyRequest? request)
    {
        request = null;
        string? operation = Str(root, "operation"), transferId = Str(root, "transferId");
        if (!IsRequestId(transferId)) return false;
        bool session = false;
        if (root.TryGetProperty("session", out JsonElement sessionValue))
        {
            if (sessionValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            session = sessionValue.GetBoolean();
        }
        switch (operation)
        {
            case "begin":
            {
                string? origin = Str(root, "origin"), name = Str(root, "fileName");
                if (origin is not { Length: > 0 and <= 512 }
                    || !Uri.TryCreate(origin, UriKind.Absolute, out Uri? page)
                    || page.Scheme is not ("http" or "https") || page.UserInfo.Length != 0
                    || page.AbsoluteUri != page.GetLeftPart(UriPartial.Authority) + "/"
                    || name is not { Length: > 0 and <= 255 } || name.Any(char.IsControl)
                    || name.IndexOfAny(['/', '\\', ':']) >= 0
                    || !TryLength(root, "length", out long? length)
                    || length is < 0 or > BrowserBodyLimits.MaxBytes)
                    return false;
                bool verifyMp4 = false, verifyWebm = false;
                if (root.TryGetProperty("mediaCheck", out JsonElement check))
                {
                    if (check.ValueKind != JsonValueKind.String || check.GetString() is not ("mp4" or "webm")) return false;
                    verifyMp4 = check.GetString() == "mp4";
                    verifyWebm = check.GetString() == "webm";
                }
                bool automatic = true;
                if (root.TryGetProperty("automatic", out JsonElement intent))
                {
                    if (intent.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
                    automatic = intent.GetBoolean();
                }
                string? pageUrl = Str(root, "pageUrl");
                if (pageUrl is not null && (!UrlPolicy.TryParse(pageUrl, out Uri parsedPage, out _) || parsedPage.Scheme is not ("http" or "https")))
                    pageUrl = null;
                string? outputContainer = Str(root, "outputContainer")?.ToLowerInvariant();
                if (outputContainer is not (null or "mp4" or "m4a" or "webm" or "mkv")) return false;

                List<BrowserBodyTrackSpec>? tracks = null;
                if (root.TryGetProperty("tracks", out JsonElement tracksElement))
                {
                    if (tracksElement.ValueKind != JsonValueKind.Array || tracksElement.GetArrayLength() is < 1 or > 2)
                        return false;
                    tracks = [];
                    foreach (JsonElement trackEl in tracksElement.EnumerateArray())
                    {
                        if (trackEl.ValueKind != JsonValueKind.Object) return false;
                        string? role = Str(trackEl, "role");
                        string? container = Str(trackEl, "container")?.ToLowerInvariant();
                        if (role is not ("video" or "audio" or "muxed") || container is not ("mp4" or "m4a" or "webm" or "ts"))
                            return false;
                        if (!TryLength(trackEl, "length", out long? trackLen) || trackLen is < 1 or > BrowserBodyLimits.MaxBytes)
                            return false;
                        string? codec = Header(trackEl, "codec", 64);
                        string? language = Header(trackEl, "language", 16);
                        tracks.Add(new BrowserBodyTrackSpec(role, container, trackLen, codec, language));
                    }
                }

                if (tracks is { Count: 2 } && (tracks.Count(track => track.Role == "audio") != 1
                    || tracks.Any(track => track.Role == "muxed")))
                    return false;
                if (tracks?.All(track => track.Length is not null) == true && length is long total
                    && tracks.Sum(track => track.Length!.Value) != total) return false;

                long? expectedPlaybackMs = null;
                if (root.TryGetProperty("expectedPlaybackMs", out var playback))
                {
                    if (playback.ValueKind != JsonValueKind.Number || !playback.TryGetInt64(out long duration)
                        || duration is < 1 or > 604800000 || automatic || length is null
                        || tracks is not { Count: >= 1 and <= 2 } || tracks.Any(t => t.Length is null)) return false;
                    expectedPlaybackMs = duration;
                }
                request = new(operation, transferId!, page.AbsoluteUri, FileNames.Sanitize(name), length,
                    Session: session, VerifyMp4: verifyMp4, Automatic: automatic, Tracks: tracks,
                    PageUrl: pageUrl, OutputContainer: outputContainer, VerifyWebm: verifyWebm, ExpectedPlaybackMs: expectedPlaybackMs);
                return true;
            }
            case "append":
            {
                string? encoded = Str(root, "chunk"), digest = Str(root, "digest");
                if (encoded is not { Length: > 0 } || encoded.Length > ((BrowserBodyLimits.ChunkBytes + 2) / 3) * 4
                    || digest is not { Length: 64 } || !digest.All(Uri.IsHexDigit)
                    || !TryLength(root, "offset", out long? offset) || offset is null or > BrowserBodyLimits.MaxBytes)
                    return false;
                int trackIndex = 0;
                if (root.TryGetProperty("trackIndex", out JsonElement ti))
                {
                    if (ti.ValueKind != JsonValueKind.Number || !ti.TryGetInt32(out trackIndex) || trackIndex is < 0 or > 1)
                        return false;
                }
                byte[]? bytes = materializeBody ? Convert.FromBase64String(encoded) : null;
                int decodedLength;
                if (bytes is not null) decodedLength = bytes.Length;
                else if (!Base64.IsValid(encoded.AsSpan(), out decodedLength))
                {
                    // IsValid is stricter than Convert about unused padding bits.
                    // Preserve the established parser contract for noncanonical input.
                    byte[] scratch = ArrayPool<byte>.Shared.Rent(BrowserBodyLimits.ChunkBytes);
                    try
                    {
                        if (!Convert.TryFromBase64Chars(encoded.AsSpan(),
                            scratch.AsSpan(0, BrowserBodyLimits.ChunkBytes), out decodedLength)) return false;
                    }
                    finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
                }
                if (decodedLength is < 1 or > BrowserBodyLimits.ChunkBytes
                    || offset.Value > BrowserBodyLimits.MaxBytes - decodedLength) return false;
                request = new(operation, transferId!, Offset: offset, Bytes: bytes, Digest: digest, Session: session, TrackIndex: trackIndex);
                return true;
            }
            case "status":
            {
                if (session) return false;
                string? origin = Str(root, "origin");
                if (origin is not { Length: > 0 and <= 512 }
                    || !Uri.TryCreate(origin, UriKind.Absolute, out Uri? page)
                    || page.Scheme is not ("http" or "https") || page.UserInfo.Length != 0
                    || page.AbsoluteUri != page.GetLeftPart(UriPartial.Authority) + "/")
                    return false;
                request = new(operation, transferId!, page.AbsoluteUri);
                return true;
            }
            case "finish":
            case "abort":
                request = new(operation, transferId!, Session: session);
                return true;
            default:
                return false;
        }
    }

    private static bool TryItem(JsonElement e, bool authorized, bool browserSubmit, out BridgeItem? item, out string error)
    {
        item = null;
        if (e.ValueKind != JsonValueKind.Object) { error = "Each item must be an object."; return false; }
        if (!UrlPolicy.TryParse(Str(e, "url"), out Uri uri, out error)) return false;

        string? originalUrl = null;
        if (browserSubmit && e.TryGetProperty("originalUrl", out JsonElement original))
        {
            if (original.ValueKind != JsonValueKind.String
                || !UrlPolicy.TryParse(original.GetString(), out Uri originalUri, out error)) return false;
            originalUrl = originalUri.AbsoluteUri;
        }

        string? originalPage = null;
        if (browserSubmit && e.TryGetProperty("originalPageUrl", out JsonElement page))
        {
            if (page.ValueKind != JsonValueKind.String || page.GetString() is not { Length: <= 4096 } address
                || !UrlPolicy.TryParse(address, out Uri parsedPage, out error)) return false;
            originalPage = parsedPage.AbsoluteUri;
        }

        string kind = Str(e, "kind") ?? "http";
        if (kind is not ("http" or "hls")) { error = "Unsupported item kind."; return false; }

        string? referer = Header(e, "referer", 2048), agent = Header(e, "userAgent", 512);
        string? sha = Str(e, "sha256");
        if (sha is not null && !HashText.TryNormalizeSha256(sha, out sha)) { error = "Invalid SHA-256."; return false; }

        string? cookie = authorized ? Header(e, "cookie", 8192) : null;
        string? authorization = authorized ? Header(e, "authorization", 4096) : null;
        if ((cookie ?? authorization) is null && authorized && (e.TryGetProperty("cookie", out _) || e.TryGetProperty("authorization", out _)))
        { error = "Invalid credential header."; return false; }

        item = new BridgeItem(uri.AbsoluteUri, Str(e, "fileName") is { Length: > 0 } n ? FileNames.Sanitize(n) : null,
            kind, referer, agent, sha, cookie, authorization, originalUrl, OriginalPageUrl: originalPage);
        error = "";
        return true;
    }

    private static bool TryBrowserActivity(JsonElement root, out BrowserActivity? activity) =>
        TryBrowserActivity(root, managed: false, out activity);

    private static bool TryBrowserActivity(JsonElement root, bool managed, out BrowserActivity? activity)
    {
        activity = null;
        string? profile = Str(root, "profile");
        if (!TryProfile(profile)
            || !root.TryGetProperty("files", out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 32)
            return false;
        var files = new List<BrowserActiveFile>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in array.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) return false;
            string? id = Str(entry, "id"), name = Str(entry, "name");
            if (!IsRequestId(id) || !id!.StartsWith("c-" + profile + "-", StringComparison.Ordinal) || !ids.Add(id)
                || name is not { Length: > 0 and <= 255 } || name.Any(char.IsControl) || name.IndexOfAny(['/', '\\', ':']) >= 0
                || !TryLength(entry, "received", out var received) || received is null
                || !TryLength(entry, "length", out var length)
                || !TryLength(entry, "start", out var start) || start is not (>= 946684800000L and <= 253402300799999L)) return false;
            bool paused = entry.TryGetProperty("paused", out var pause) && pause.ValueKind == JsonValueKind.True;
            bool canResume = entry.TryGetProperty("canResume", out var resume) && resume.ValueKind == JsonValueKind.True;
            IReadOnlyList<string> hosts = Array.Empty<string>();
            if (managed && (!TryBrowserHosts(entry, out hosts) || hosts.Count == 0)) return false;
            files.Add(new(id, name, received.Value, length, DateTimeOffset.FromUnixTimeMilliseconds(start.Value).UtcDateTime,
                managed ? false : paused, managed ? false : canResume, hosts, managed));
        }
        bool explicitlyFollowed = root.TryGetProperty("explicit", out var follow) && follow.ValueKind == JsonValueKind.True;
        activity = new(profile!, files, explicitlyFollowed);
        return true;
    }

    private static bool TryProfile(string? profile) =>
        profile is { Length: >= 8 and <= 36 } && profile.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static bool IsManagedDownloadId(string? id, string profile) =>
        IsRequestId(id) && id!.StartsWith("c-" + profile + "-", StringComparison.Ordinal);

    private static bool TryBrowserHosts(JsonElement root, out IReadOnlyList<string> hosts)
    {
        hosts = Array.Empty<string>();
        if (!root.TryGetProperty("hosts", out JsonElement array) || array.ValueKind != JsonValueKind.Array
            || array.GetArrayLength() > 8) return false;

        var normalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonElement entry in array.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { Length: > 0 and <= 253 } value
                || !TryNormalizeBrowserHost(value, out string host)) return false;
            normalized.Add(host);
        }
        hosts = normalized.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return true;
    }

    private static bool TryNormalizeBrowserHost(string value, out string host)
    {
        host = "";
        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal) || value.EndsWith('.')
            || value.Contains('/') || value.Contains('\\') || value.Contains('@')
            || value.Contains('?') || value.Contains('#') || value.Contains('*') || value.Any(char.IsControl))
            return false;
        string ipText = value.StartsWith('[') && value.EndsWith(']') ? value[1..^1] : value;
        if (System.Net.IPAddress.TryParse(ipText, out System.Net.IPAddress? address))
        {
            host = address.ToString().ToLowerInvariant();
            return true;
        }
        if (value.Contains(':')) return false;
        try { value = new System.Globalization.IdnMapping().GetAscii(value).ToLowerInvariant(); }
        catch (ArgumentException) { return false; }
        if (Uri.CheckHostName(value) != UriHostNameType.Dns || value.Length > 253) return false;
        foreach (string label in value.Split('.'))
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-'
                || label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) return false;
        host = value;
        return true;
    }

    private static readonly HashSet<string> DiagnosticFields =
    [
        "stage", "caseId", "attempt", "job", "browserId", "state", "method", "status", "mime", "bytes", "total",
        "proof", "attachment", "ranges", "redirected", "query", "named", "signedIn", "reuse", "native", "finalRoute",
        "chromeError", "chromeStarted", "routeMatch", "elapsedMs", "nativeMs", "dispatchMs", "probeMs", "acceptMs", "stageMs", "clickToAcceptMs",
        "source", "ready", "generation", "playing", "height", "durationMs", "preview", "refresh", "quick", "serviceWorker",
        "route", "reason", "worker", "multiplePlayers", "sourceKind", "scoped", "eligible", "rejected", "ranked", "verified", "compatible", "selected", "expired", "conflict", "expectedDurationMs", "actualDurationMs", "expectedHeight", "actualHeight", "fingerprints", "paths", "groups", "direct", "witnessed", "index", "budget", "hasAudio", "hasVideo", "cacheHit", "prefetch", "policy", "dropped",
        "boundPlayer", "boundPost", "responses", "exactMatches", "directMatches", "candidates", "postLookup", "observedLookups",
        "witnesses", "witnessPaths", "objectKind", "contentBuild", "tracks", "completeTracks", "retainedBytes", "retentionCause", "postDeclarations", "bodyProof", "attemptedBody", "subtitleFailures", "reservedParents"
    ];

    private static bool TryBrowserDiagnostics(JsonElement root, out List<BrowserDiagnostic> entries)
    {
        entries = [];
        if (!root.TryGetProperty("entries", out JsonElement list) || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() is < 1 or > 16) return false;
        foreach (JsonElement entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !Guid.TryParseExact(Str(entry, "id"), "D", out Guid id)
                || !entry.TryGetProperty("utc", out JsonElement utc) || utc.ValueKind != JsonValueKind.Number
                || !utc.TryGetInt64(out long milliseconds) || milliseconds is < 1 or > 253402300799999) return false;
            string? build = Str(entry, "build"), kind = Str(entry, "kind"), code = Str(entry, "code");
            string? page = Str(entry, "page"), resource = Str(entry, "resource");
            if (!DiagnosticToken(build) || !DiagnosticToken(code)
                || kind is not ("chrome-miss" or "chrome-result" or "handoff" or "media-failed" or "download-failed" or "acquisition" or "startup-timing" or "development-step")
                || !DiagnosticRoute(page) || !DiagnosticRoute(resource)
                || !entry.TryGetProperty("facts", out JsonElement facts) || facts.ValueKind != JsonValueKind.Object
                || facts.GetRawText().Length > 2500) return false;
            foreach (JsonProperty fact in facts.EnumerateObject())
            {
                if (!DiagnosticFields.Contains(fact.Name)) return false;
                if (fact.Name == "caseId")
                {
                    if (fact.Value.ValueKind != JsonValueKind.String
                        || !Guid.TryParseExact(fact.Value.GetString(), "D", out _)) return false;
                    continue;
                }
                if (fact.Value.ValueKind is JsonValueKind.True or JsonValueKind.False) continue;
                if (fact.Value.ValueKind == JsonValueKind.Number && fact.Value.TryGetInt64(out long number) && number >= 0) continue;
                if (fact.Value.ValueKind != JsonValueKind.String) return false;
                string value = fact.Value.GetString()!;
                bool valid = fact.Name switch
                {
                    "finalRoute" => DiagnosticRoute(value),
                    "mime" => value.Length <= 97 && value.Count(c => c == '/') == 1
                        && value.All(c => char.IsAsciiLetterOrDigit(c) || "!#$&^_.+-/".Contains(c)),
                    "observedLookups" => value.Length <= 400 && value.Split(',').All(DiagnosticToken),
                    _ => DiagnosticToken(value)
                };
                if (!valid) return false;
            }
            if (kind == "acquisition" && !facts.TryGetProperty("caseId", out _)) return false;
            entries.Add(new BrowserDiagnostic(id, DateTimeOffset.FromUnixTimeMilliseconds(milliseconds), build!, kind, code!, page, resource, facts.Clone()));
        }
        return true;
    }

    private static bool DiagnosticToken(string? value) => value is { Length: > 0 and <= 96 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '+' or ':' or '-');

    private static bool DiagnosticRoute(string? value) => value is null or "blob" or "data"
        || value.Length <= 400 && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
        && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && uri.AbsolutePath.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '*' or '.');

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    internal static bool IsRequestId(string? id) =>
        id is { Length: >= 8 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool TryLength(JsonElement element, string name, out long? length)
    {
        length = null;
        if (!element.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long bytes) || bytes < 0) return false;
        length = bytes;
        return true;
    }

    private static string? Header(JsonElement e, string name, int max)
    {
        string? value = Str(e, name);
        return value is { Length: > 0 } && value.Length <= max && !value.Any(c => c is '\r' or '\n' or '\0') ? value : null;
    }
}