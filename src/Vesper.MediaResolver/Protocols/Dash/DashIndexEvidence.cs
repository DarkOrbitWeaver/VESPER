using System.Buffers.Binary;
using Vesper.MediaResolver.Models;

namespace Vesper.MediaResolver.Protocols.Dash;

/// <summary>Conservative flat ISO BMFF segment index reader. Evidence only, never a transfer recipe.</summary>
internal static class DashIndexEvidence
{
    internal const int MaxIndexBytes = 64 * 1024;
    private const long MaxSafeInteger = 9_007_199_254_740_991;

    internal static SegmentPlan? Parse(Uri url, ByteRange init, ByteRange index,
        ReadOnlySpan<byte> bytes, long fileLength, int maxSegments)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("https" or "http") || url.UserInfo.Length != 0
            || url.Fragment.Length != 0 || fileLength <= 0 || fileLength > MaxSafeInteger
            || init.Offset != 0 || init.Length <= 0 || index.Offset != init.Length
            || index.Length != bytes.Length || bytes.Length is < 32 or > MaxIndexBytes
            || index.Offset > fileLength - bytes.Length
            || BinaryPrimitives.ReadUInt32BigEndian(bytes) != bytes.Length
            || !bytes.Slice(4, 4).SequenceEqual("sidx"u8))
            return null;
        int version = bytes[8];
        if (version is not (0 or 1) || bytes[9] != 0 || bytes[10] != 0 || bytes[11] != 0)
            return null;
        uint timescale = BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]);
        int countOffset = version == 0 ? 30 : 38;
        if (timescale == 0 || bytes.Length < countOffset + 2) return null;
        ulong earliest = version == 0 ? BinaryPrimitives.ReadUInt32BigEndian(bytes[20..])
            : BinaryPrimitives.ReadUInt64BigEndian(bytes[20..]);
        ulong firstOffset = version == 0 ? BinaryPrimitives.ReadUInt32BigEndian(bytes[24..])
            : BinaryPrimitives.ReadUInt64BigEndian(bytes[28..]);
        // Require contiguous coverage of the entire post-index file. Hierarchical,
        // gapped, partial and external index layouts are outside this subset.
        if (firstOffset != 0 || earliest != 0 || bytes[countOffset - 2] != 0 || bytes[countOffset - 1] != 0)
            return null;
        int count = BinaryPrimitives.ReadUInt16BigEndian(bytes[countOffset..]);
        int pos = countOffset + 2;
        if (count <= 0 || count > Math.Min(maxSegments, 4096) || bytes.Length - pos != count * 12)
            return null;
        long offset = index.Offset + index.Length;
        double elapsed = 0;
        var segments = new List<MediaSegment>(count);
        for (int i = 0; i < count; i++, pos += 12)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(bytes[pos..]);
            uint ticks = BinaryPrimitives.ReadUInt32BigEndian(bytes[(pos + 4)..]);
            if ((size & 0x80000000u) != 0 || size == 0 || ticks == 0 || offset > fileLength - size)
                return null;
            double duration = (double)ticks / timescale;
            segments.Add(new MediaSegment(url, duration, new ByteRange(offset, size), StartSeconds: elapsed));
            offset += size;
            elapsed += duration;
        }
        if (offset != fileLength) return null;
        return new SegmentPlan { InitializationUrl = url, InitializationRange = init,
            Segments = segments, TotalDurationSeconds = elapsed, IsFragmentedMp4 = true };
    }
}
