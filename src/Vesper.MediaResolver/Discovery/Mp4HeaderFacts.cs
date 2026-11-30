using System.Buffers.Binary;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Security;
using Vesper.Shared;
using Vesper.MediaResolver.Formats;

namespace Vesper.MediaResolver.Discovery;

/// <summary>
/// Facts from an MP4's bounded track table, at the start or a verified top-level tail boundary.
/// </summary>
internal sealed record DirectMediaFacts(bool HasVideo, bool HasAudio, int? Width, int? Height,
    string? VideoCodec, string? AudioCodec, double? DurationSeconds, bool Encrypted, bool CompleteFileCandidate = true,
    long? MaxChunkOffset = null, bool Fragmented = false);

internal static class Mp4HeaderFacts
{

    // Unresolved prefixes are not positive evidence. Veto only contradictory
    // structure, an empty resource, or an identifiable non-media response.
    internal static MediaError? DirectFileProblem(Uri url, ProbeResult probe, ReadOnlySpan<byte> prefix,
        out bool layoutUnverified)
    {
        var layout = probe.ContentLength is long total ? Mp4TopLevelExtent.Inspect(prefix, total) : Mp4Layout.Unresolved;
        layoutUnverified = layout == Mp4Layout.Unresolved;
        string? reason = probe.InvalidExtent ? "the server returned an invalid media extent"
            : probe.ContentLength == 0 ? "the response is empty" : layout switch
        {
            Mp4Layout.Invalid => "the MP4 box structure contradicts the HTTP resource extent",
            Mp4Layout.Initialization => "this is an MP4 initialization segment without samples",
            Mp4Layout.Fragment => "this is an MP4 media fragment without movie metadata",
            _ => LooksLikeHtml(prefix) ? "the response contains HTML, not an MP4" : null,
        };
        return reason is null ? null : MediaErrors.NoMedia($"{UrlRedactor.Redact(url)}: {reason}.", browserMayHelp: true);
    }

    private static bool LooksLikeHtml(ReadOnlySpan<byte> prefix)
    {
        prefix = prefix[..Math.Min(prefix.Length, 256)];
        if (prefix.StartsWith("\uFEFF"u8)) prefix = prefix[3..];
        while (!prefix.IsEmpty && prefix[0] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t') prefix = prefix[1..];
        return prefix.Length >= 14 && System.Text.Ascii.EqualsIgnoreCase(prefix[..14], "<!doctype html"u8)
            || prefix.Length >= 6 && System.Text.Ascii.EqualsIgnoreCase(prefix[..5], "<html"u8)
                && prefix[5] is (byte)'>' or (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t';
    }

    // Follow declared top-level sizes, never search sample bytes for a fake moov signature.
    internal static long? TailOffset(ReadOnlySpan<byte> prefix, long total, int budget)
    {
        if (prefix.Length < 8 || Name(prefix.Slice(4, 4)) != "ftyp") return null;
        long offset = 0;
        while (offset <= prefix.Length - 8)
        {
            var box = prefix[(int)offset..];
            ulong length = BinaryPrimitives.ReadUInt32BigEndian(box);
            int header = 8;
            if (length == 1)
            {
                if (box.Length < 16) return null;
                length = BinaryPrimitives.ReadUInt64BigEndian(box[8..]);
                header = 16;
            }
            if (length < (ulong)header || length > (ulong)(total - offset)) return null;
            string type = Name(box.Slice(4, 4));
            long end = offset + (long)length;
            if (end > prefix.Length)
                return type == "mdat" && end < total && total - end <= budget ? end : null;
            if (type is "moov" or "moof" or "styp") return null;
            offset = end;
        }
        return null;
    }

    // Same bounded mdat-prefix sampling as the browser witness. The payload
    // may be shared or only a prefix of the real file: matching is a ranking
    // hint, not a delivery validator. Never scan arbitrary bytes for "mdat".
    internal static IReadOnlyList<string> PayloadFingerprints(ReadOnlySpan<byte> prefix, long total)
    {
        const int sampleBytes = 512;
        if (total < prefix.Length || prefix.Length < 8) return [];
        var result = new List<string>(4);
        long offset = 0;
        Span<bool> values = stackalloc bool[256];
        for (int i = 0; i < 64 && offset <= prefix.Length - 8 && result.Count < 4; i++)
        {
            var box = prefix[(int)offset..];
            ulong length = BinaryPrimitives.ReadUInt32BigEndian(box);
            int header = 8;
            if (length == 1)
            {
                if (box.Length < 16) break;
                length = BinaryPrimitives.ReadUInt64BigEndian(box[8..]);
                header = 16;
            }
            else if (length == 0) length = (ulong)(total - offset);
            if (length < (ulong)header || length > (ulong)(total - offset)) break;
            if (box.Slice(4, 4).SequenceEqual("mdat"u8) && length >= (ulong)(header + sampleBytes)
                && box.Length >= header + sampleBytes)
            {
                var sample = box.Slice(header, sampleBytes);
                values.Clear();
                int distinct = 0;
                foreach (byte value in sample)
                    if (!values[value]) { values[value] = true; distinct++; }
                if (distinct >= 32 && !sample[..32].SequenceEqual(sample[^32..]))
                {
                    string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sample)).ToLowerInvariant();
                    if (!result.Contains(digest, StringComparer.Ordinal)) result.Add(digest);
                }
            }
            if (length > (ulong)(prefix.Length - offset)) break;
            offset += (long)length;
        }
        return result;
    }

    internal static DirectMediaFacts? ReadTail(ReadOnlySpan<byte> tail)
    {
        while (TryBox(tail, out string type, out _, out int size))
        {
            if (type == "moov") return Read(tail[..size]);
            if (type is not ("free" or "skip" or "wide")) return null;
            tail = tail[size..];
        }
        return null;
    }

    public static DirectMediaFacts? Read(ReadOnlySpan<byte> data, long? resourceLength = null)
    {
        if (!TryBox(data, out string first, out _, out _) || first is not ("ftyp" or "styp" or "moov")) return null;
        if (!TryFind(data, "moov", out ReadOnlySpan<byte> moov)) return null;

        bool video = false, audio = false, encrypted = false, fragmented = false;
        int? width = null, height = null;
        string? videoCodec = null, audioCodec = null;
        double? duration = null;
        ulong? mehdTicks = null;
        uint movieScale = 0;
        long? maxChunk = null;

        ReadOnlySpan<byte> rest = moov;
        while (!rest.IsEmpty)
        {
            if (!TryBox(rest, out string type, out ReadOnlySpan<byte> body, out int size)) return null;
            if (type == "mvhd" && body.Length >= 20)
            {
                bool wide = body[0] == 1;
                if (wide && body.Length >= 32)
                {
                    movieScale = BinaryPrimitives.ReadUInt32BigEndian(body[20..]);
                    ulong ticks = BinaryPrimitives.ReadUInt64BigEndian(body[24..]);
                    if (movieScale > 0 && ticks is > 0 and < ulong.MaxValue) duration = ticks / (double)movieScale;
                }
                else if (body[0] == 0)
                {
                    movieScale = BinaryPrimitives.ReadUInt32BigEndian(body[12..]);
                    uint ticks = BinaryPrimitives.ReadUInt32BigEndian(body[16..]);
                    if (movieScale > 0 && ticks is > 0 and < uint.MaxValue) duration = ticks / (double)movieScale;
                }
            }
            else if (type == "mvex")
            {
                fragmented = true;
                if (TryFind(body, "mehd", out ReadOnlySpan<byte> mehd) && mehd.Length >= 8)
                {
                    if (mehd[0] == 1 && mehd.Length >= 12)
                        mehdTicks = BinaryPrimitives.ReadUInt64BigEndian(mehd[4..]);
                    else if (mehd[0] == 0)
                        mehdTicks = BinaryPrimitives.ReadUInt32BigEndian(mehd[4..]);
                }
            }
            else if (type == "trak")
            {
                if (!ReadTrack(body, out string? handler, out string? format, out int? w, out int? h, out bool protectedTrack, out long? trackChunk))
                    return null;
                encrypted |= protectedTrack;
                if (trackChunk is long chunk && (maxChunk is null || chunk > maxChunk)) maxChunk = chunk;
                if (handler == "vide" && !video)
                {
                    video = true;
                    width = w;
                    height = h;
                    videoCodec = CodecInfo.NormalizeVideo(format);
                }
                else if (handler == "soun" && !audio)
                {
                    audio = true;
                    audioCodec = CodecInfo.NormalizeAudio(format);
                }
            }
            rest = rest[size..];
        }

        if (duration is null && movieScale > 0 && mehdTicks is > 0 and < ulong.MaxValue)
            duration = mehdTicks.Value / (double)movieScale;

        bool sidxCoversResource = false;
        if (fragmented && TryReadSidx(data, out long indexedEnd, out double? sidxDuration))
        {
            duration ??= sidxDuration;
            sidxCoversResource = resourceLength is long expected && expected > 0 && indexedEnd == expected;
        }

        if (duration is > 31_536_000) duration = null;
        bool complete = !fragmented || sidxCoversResource;
        return video || audio ? new(video, audio, width, height, videoCodec, audioCodec, duration, encrypted,
            CompleteFileCandidate: complete, MaxChunkOffset: maxChunk, Fragmented: fragmented) : null;
    }

    // ISO/IEC 14496-12 §8.16.3 Segment Index Box (sidx). Proves a DASH OnDemand self-initializing
    // representation spans every subsegment up to Content-Length and supplies exact duration when mvhd is 0.
    private static bool TryReadSidx(ReadOnlySpan<byte> data, out long indexedEnd, out double? durationSeconds)
    {
        indexedEnd = 0;
        durationSeconds = null;
        int offset = 0;
        while (offset < data.Length)
        {
            if (!TryBox(data[offset..], out string type, out ReadOnlySpan<byte> body, out int size)) break;
            int boxEnd = offset + size;
            if (type == "sidx")
            {
                if (body.Length < 12) return false;
                byte version = body[0];
                if (version > 1) return false;
                uint timescale = BinaryPrimitives.ReadUInt32BigEndian(body[8..]);
                if (timescale == 0) return false;
                ulong firstOffset;
                ushort refCount;
                int cursor;
                if (version == 0)
                {
                    if (body.Length < 24) return false;
                    firstOffset = BinaryPrimitives.ReadUInt32BigEndian(body[16..]);
                    refCount = BinaryPrimitives.ReadUInt16BigEndian(body[22..]);
                    cursor = 24;
                }
                else
                {
                    if (body.Length < 32) return false;
                    firstOffset = BinaryPrimitives.ReadUInt64BigEndian(body[24..]);
                    refCount = BinaryPrimitives.ReadUInt16BigEndian(body[30..]);
                    cursor = 32;
                }
                if (refCount == 0 || body.Length < cursor + refCount * 12 || firstOffset > (ulong)long.MaxValue) return false;
                long totalBytes = 0;
                ulong totalTicks = 0;
                for (int i = 0; i < refCount; i++)
                {
                    var entry = body.Slice(cursor + i * 12, 12);
                    uint info = BinaryPrimitives.ReadUInt32BigEndian(entry);
                    if ((info >> 31) != 0) return false; // hierarchical sidx reference; do not claim media extent
                    uint refSize = info & 0x7FFF_FFFFu;
                    uint subDur = BinaryPrimitives.ReadUInt32BigEndian(entry[4..]);
                    if (refSize == 0) return false;
                    totalBytes += refSize;
                    totalTicks += subDur;
                }
                if (totalBytes <= 0 || (ulong)boxEnd + firstOffset > (ulong)(long.MaxValue - totalBytes)) return false;
                indexedEnd = boxEnd + (long)firstOffset + totalBytes;
                if (totalTicks > 0) durationSeconds = totalTicks / (double)timescale;
                return true;
            }
            offset = boxEnd;
        }
        return false;
    }

    private static bool ReadTrack(ReadOnlySpan<byte> trak, out string? handler, out string? format,
        out int? width, out int? height, out bool encrypted, out long? maxChunkOffset)
    {
        handler = format = null;
        width = height = null;
        encrypted = false;
        maxChunkOffset = null;
        if (TryFind(trak, "tkhd", out ReadOnlySpan<byte> tkhd) && tkhd.Length >= 8)
        {
            // Width and height close the box as 16.16 fixed-point numbers.
            uint w = BinaryPrimitives.ReadUInt32BigEndian(tkhd[^8..]) >> 16;
            uint h = BinaryPrimitives.ReadUInt32BigEndian(tkhd[^4..]) >> 16;
            if (w is > 0 and <= 16384 && h is > 0 and <= 16384) (width, height) = ((int)w, (int)h);
        }
        if (!TryFind(trak, "mdia", out ReadOnlySpan<byte> mdia)
            || !TryFind(mdia, "hdlr", out ReadOnlySpan<byte> hdlr) || hdlr.Length < 12)
            return false;
        handler = Name(hdlr.Slice(8, 4));
        if (handler is not ("vide" or "soun")) return true;
        if (!TryFind(mdia, "minf", out ReadOnlySpan<byte> minf) || !TryFind(minf, "stbl", out ReadOnlySpan<byte> stbl)
            || !TryFind(stbl, "stsd", out ReadOnlySpan<byte> stsd) || stsd.Length < 16)
            return false;
        uint entries = BinaryPrimitives.ReadUInt32BigEndian(stsd[4..]);
        if (entries == 0) return false;
        ReadOnlySpan<byte> descriptions = stsd[8..];
        for (uint i = 0; i < entries; i++)
        {
            if (!TryBox(descriptions, out string entry, out _, out int size)) return false;
            format ??= entry;
            encrypted |= entry is "encv" or "enca";
            descriptions = descriptions[size..];
        }
        maxChunkOffset = MaxChunkOffset(stbl);
        return true;
    }

    // Chunk offsets are absolute file positions. An offset at or beyond the
    // declared resource end is positive evidence that this is not a whole file.
    internal static bool SamplesOutsideExtent(DirectMediaFacts? facts, long? extent) =>
        facts is { MaxChunkOffset: long offset } && extent is long length && offset >= length;

    private static long? MaxChunkOffset(ReadOnlySpan<byte> stbl)
    {
        bool wide = false;
        if (!TryFind(stbl, "stco", out var table))
        {
            if (!TryFind(stbl, "co64", out table)) return null;
            wide = true;
        }
        if (table.Length < 8) return null;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(table[4..]);
        int width = wide ? 8 : 4;
        if (count == 0 || count > (table.Length - 8) / width) return null;
        long max = 0;
        for (int i = 0; i < (int)count; i++)
        {
            var entry = table[(8 + i * width)..];
            long offset = wide ? (long)Math.Min(BinaryPrimitives.ReadUInt64BigEndian(entry), (ulong)long.MaxValue)
                : BinaryPrimitives.ReadUInt32BigEndian(entry);
            max = Math.Max(max, offset);
        }
        return max;
    }

    private static bool TryFind(ReadOnlySpan<byte> boxes, string wanted, out ReadOnlySpan<byte> body)
    {
        while (TryBox(boxes, out string type, out body, out int size))
        {
            if (type == wanted) return true;
            boxes = boxes[size..];
        }
        body = default;
        return false;
    }

    // A box counts only when all of it is inside the bytes read. A cut-off box ends the walk.
    private static bool TryBox(ReadOnlySpan<byte> data, out string type, out ReadOnlySpan<byte> body, out int size)
    {
        type = "";
        body = default;
        size = 0;
        if (data.Length < 8) return false;
        ulong length = BinaryPrimitives.ReadUInt32BigEndian(data);
        int header = 8;
        if (length == 1)
        {
            if (data.Length < 16) return false;
            length = BinaryPrimitives.ReadUInt64BigEndian(data[8..]);
            header = 16;
        }
        if (length < (ulong)header || length > (ulong)data.Length) return false;
        type = Name(data.Slice(4, 4));
        size = (int)length;
        body = data.Slice(header, size - header);
        return true;
    }

    private static string Name(ReadOnlySpan<byte> four) => string.Create(4, four.ToArray(), static (chars, bytes) =>
    {
        for (int i = 0; i < 4; i++) chars[i] = bytes[i] is >= 0x20 and < 0x7f ? (char)bytes[i] : '?';
    });
}
