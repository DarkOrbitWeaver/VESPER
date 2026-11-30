using System.Security.Cryptography;
using System.Text;

namespace Vesper.MediaResolver.Models;

/// <summary>Cross-checks player-observed URL digests against parsed media segments.
/// A match is a membership observation, never proof of byte identity or authority to download.</summary>
public static class ManifestPlaybackEvidence
{
    public const int MaxWitnesses = 24;
    private const int MaxInspectedAddresses = 32_768;

    public static int CountMatches(IEnumerable<MediaRepresentation> representations,
        IReadOnlyList<string>? witnesses, CancellationToken ct = default) => MatchingWitnesses(representations, witnesses, ct).Count;

    // Only echo digests the caller supplied. A count alone cannot recheck the
    // same relationship after the player's rolling witness window moves.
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
            // Initialization segments, manifests and encryption keys can be shared
            // by different assets. Only actual media segment addresses count.
            if (representation.Protocol is not (StreamProtocol.Hls or StreamProtocol.Dash)) continue;
            IEnumerable<Uri> addresses = (representation.Segments?.Segments.Select(segment => segment.Url)
                ?? Enumerable.Empty<Uri>()).Concat(representation.PlaybackEvidenceUrls);
            foreach (Uri address in addresses)
            {
                if (++inspected > MaxInspectedAddresses) return matched;
                ct.ThrowIfCancellationRequested();
                if (!address.IsAbsoluteUri || address.Scheme is not ("http" or "https")
                    || address.UserInfo.Length != 0 || address.AbsoluteUri.Length > 4096) continue;
                string exact = address.AbsoluteUri.Split('#', 2)[0];
                string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(exact)));
                if (remaining.Remove(digest)) matched.Add(digest.ToLowerInvariant());
                if (remaining.Count == 0) return matched;
            }
        }
        return matched;
    }

    // A negative membership check is useful only when the complete selected
    // representation was enumerated. A shared address with different byte
    // ranges, a sampled master, or a sibling representation is inconclusive.
    public static bool IsWholeSegmentCatalogue(IReadOnlyList<MediaRepresentation> representations) =>
        representations is [var rep] && rep.Protocol is (StreamProtocol.Hls or StreamProtocol.Dash)
        && rep.Segments is { HasDiscontinuities: false, Segments.Count: > 0 and <= MaxInspectedAddresses } plan
        && rep.PlaybackEvidenceUrls.Count == 0
        && plan.Segments.All(s => s.Range is null && s.Url.IsAbsoluteUri && s.Url.Scheme is ("http" or "https")
            && s.Url.UserInfo.Length == 0 && s.Url.Fragment.Length == 0 && s.Url.AbsoluteUri.Length <= 4096
            && s.Url != plan.InitializationUrl);

    private static bool IsFingerprint(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
