using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Vesper.MediaResolver.Models;

/// <summary>Cross-checks exact player-observed URL or byte-range digests against media segments.
/// Membership is never proof of byte identity or authority to download.</summary>
public static class ManifestPlaybackEvidence
{
    public const int MaxWitnesses = 24;
    private const int MaxInspectedAddresses = 32_768;
    private const long MaxSafeJsInteger = 9_007_199_254_740_991;

    public static int CountMatches(IEnumerable<MediaRepresentation> representations,
        IReadOnlyList<string>? witnesses, CancellationToken ct = default) => MatchingWitnesses(representations, witnesses, ct).Count;

    public static IReadOnlyList<string> MatchingWitnesses(IEnumerable<MediaRepresentation> representations,
        IReadOnlyList<string>? witnesses, CancellationToken ct = default)
    {
        if (witnesses is null || witnesses.Count is 0 or > MaxWitnesses) return [];
        var remaining = new HashSet<string>(witnesses.Where(IsFingerprint), StringComparer.OrdinalIgnoreCase);
        if (remaining.Count == 0) return [];
        var matched = new List<string>(remaining.Count);
        int inspected = 0;
        foreach (var representation in representations)
        {
            if (representation.Protocol is not (StreamProtocol.Hls or StreamProtocol.Dash)
                && representation.PlaybackIndexEvidence is null) continue;
            var plan = representation.PlaybackIndexEvidence ?? representation.Segments;
            foreach (var segment in plan?.Segments ?? [])
            {
                if (++inspected > MaxInspectedAddresses) return matched;
                ct.ThrowIfCancellationRequested();
                if (!DistinctFromInitialization(segment, plan!)) continue;
                Match(segment.Url, segment.Range);
                if (remaining.Count == 0) return matched;
            }
            // Sampled variant addresses remain ranking hints, not complete proof.
            foreach (Uri address in representation.PlaybackEvidenceUrls)
            {
                if (++inspected > MaxInspectedAddresses) return matched;
                ct.ThrowIfCancellationRequested();
                if (plan?.InitializationUrl == address) continue;
                Match(address, null);
                if (remaining.Count == 0) return matched;
            }
        }
        return matched;

        void Match(Uri address, ByteRange? range)
        {
            if (!ValidAddress(address) || range is { } extent && !ValidRange(extent)) return;
            string exact = address.AbsoluteUri.Split('#', 2)[0];
            string input = range is { } r
                ? "vesper-range-v1\n" + exact + "\n" + r.Offset.ToString(CultureInfo.InvariantCulture)
                    + "\n" + r.Length.ToString(CultureInfo.InvariantCulture)
                : exact;
            string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
            if (remaining.Remove(digest)) matched.Add(digest.ToLowerInvariant());
        }
    }

    // Do not let incomplete, discontinuous or sibling catalogues certify
    // uniqueness. An exact range can distinguish media from a shared init URL.
    public static bool IsWholeSegmentCatalogue(IReadOnlyList<MediaRepresentation> representations) =>
        representations is [var rep] && (rep.Protocol is (StreamProtocol.Hls or StreamProtocol.Dash)
            || rep.Protocol == StreamProtocol.Http && rep.PlaybackIndexEvidence is not null)
        && (rep.PlaybackIndexEvidence ?? rep.Segments) is { HasDiscontinuities: false, Segments.Count: > 0 and <= MaxInspectedAddresses } plan
        && rep.PlaybackEvidenceUrls.Count == 0
        && plan.Segments.All(s => ValidAddress(s.Url) && s.Url.Fragment.Length == 0
            && (s.Range is not { } range || ValidRange(range))
            && DistinctFromInitialization(s, plan));

    private static bool ValidAddress(Uri address) => address.IsAbsoluteUri && address.Scheme is ("http" or "https")
        && address.UserInfo.Length == 0 && address.AbsoluteUri.Length <= 4096;

    private static bool ValidRange(ByteRange range) => range.Offset >= 0 && range.Length > 0
        && range.Offset <= MaxSafeJsInteger && range.Length <= MaxSafeJsInteger
        && range.Offset <= MaxSafeJsInteger - range.Length + 1;

    private static bool DistinctFromInitialization(MediaSegment segment, SegmentPlan plan) =>
        segment.Url != plan.InitializationUrl
        || segment.Range is { } media && plan.InitializationRange is { } init
            && ValidRange(media) && ValidRange(init) && (media.End < init.Offset || init.End < media.Offset);

    private static bool IsFingerprint(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
