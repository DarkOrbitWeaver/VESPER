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
    long? MaxChunkOffset = null, bool Fragmented = false, HdrKind? Hdr = null);

internal static class Mp4HeaderFacts
{

    // Unresolved prefixes are not positive evidence. Veto only contradictory
    // structure, an empty resource, or an identifiable non-media response.
    internal static MediaError? DirectFileProblem(Uri url, ProbeResult probe, ReadOnlySpan<byte> prefix,
        out bool layoutUnverified, Mp4Layout? verifiedLayout = null)
    {
        var layout = verifiedLayout ?? (probe.ContentLength is long total ? Mp4TopLevelExtent.Inspect(prefix, total) : Mp4Layout.Unresolved);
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
                AddPayloadSample(box.Slice(header, sampleBytes), result);
            if (length > (ulong)(prefix.Length - offset)) break;
            offset += (long)length;
        }
        return result;
    }

    // Whole-object verification already consumes the complete response. Scan
    // top-level boxes as it passes, retaining only a header and one sample.
    // This also resolves layouts that a bounded prefix cannot classify.
    internal sealed class ProofScanner(long total)
    {
        private readonly byte[] _header = new byte[16];
        private readonly byte[] _sample = new byte[512];
        private readonly List<string> _samples = new(4);
        private long _position, _remaining;
        private int _used, _needed = 8, _sampleUsed, _boxes;
        private bool _sampling, _movie, _media, _fragment, _invalid, _limited;

        internal IReadOnlyList<string> Samples => _samples;
        internal Mp4Layout Layout => _invalid ? Mp4Layout.Invalid
            : _limited || _position != total ? Mp4Layout.Unresolved
            : _remaining != 0 || _used != 0 ? Mp4Layout.Invalid
            : !_media ? _movie && !_fragment ? Mp4Layout.Initialization : Mp4Layout.Invalid
            : !_movie ? _fragment ? Mp4Layout.Fragment : Mp4Layout.Invalid
            : _fragment ? Mp4Layout.Fragmented : Mp4Layout.Progressive;

        // A strong HTTP validator permits skipping a declared box body. Never
        // skip an unfinished header or sample, or inspect arbitrary offsets.
        internal long? NextProbeOffset()
        {
            if (_invalid || _limited) return null;
            if (_remaining > 0 && !_sampling)
            {
                _position += _remaining;
                _remaining = 0;
            }
            return _position < total && _boxes < 64 && _samples.Count < 4 ? _position : null;
        }

        internal void Append(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty && !_invalid && !_limited)
            {
                if (_remaining > 0)
                {
                    int count = (int)Math.Min(_remaining, bytes.Length);
                    if (_sampling)
                    {
                        int take = Math.Min(count, _sample.Length - _sampleUsed);
                        bytes[..take].CopyTo(_sample.AsSpan(_sampleUsed));
                        _sampleUsed += take;
                        if (_sampleUsed == _sample.Length)
                        {
                            AddPayloadSample(_sample, _samples);
                            _sampling = false;
                        }
                    }
                    _remaining -= count;
                    _position += count;
                    bytes = bytes[count..];
                    continue;
                }
                int copied = Math.Min(bytes.Length, _needed - _used);
                bytes[..copied].CopyTo(_header.AsSpan(_used));
                _used += copied;
                _position += copied;
                bytes = bytes[copied..];
                if (_used < _needed) continue;
                var status = Mp4TopLevelExtent.ReadBox(_header.AsSpan(0, _used), total - _position + _used,
                    out int headerSize, out long size);
                if (status == Mp4TopLevelExtent.BoxStatus.NeedMoreBytes)
                {
                    _needed = headerSize;
                    continue;
                }
                if (status == Mp4TopLevelExtent.BoxStatus.Invalid) { _invalid = true; break; }
                if (++_boxes > 100_000) { _limited = true; break; }
                var type = _header.AsSpan(4, 4);
                if (type.SequenceEqual("moov"u8))
                {
                    if (_movie) { _invalid = true; break; }
                    _movie = true;
                }
                else if (type.SequenceEqual("moof"u8)) _fragment = true;
                bool mdat = type.SequenceEqual("mdat"u8);
                _remaining = size - headerSize;
                _media |= mdat && _remaining > 0;
                _sampling = mdat && _remaining >= _sample.Length && _samples.Count < 4 && _boxes <= 64;
                _sampleUsed = 0;
                _used = 0;
                _needed = 8;
            }
        }
    }

    private static void AddPayloadSample(ReadOnlySpan<byte> sample, List<string> result)
    {
        Span<bool> values = stackalloc bool[256];
        values.Clear();
        int distinct = 0;
        foreach (byte value in sample)
            if (!values[value]) { values[value] = true; distinct++; }
        if (distinct < 32 || sample[..32].SequenceEqual(sample[^32..])) return;
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sample)).ToLowerInvariant();
        if (!result.Contains(digest, StringComparer.Ordinal)) result.Add(digest);
    }

    // Enrich metadata from the same validated HTTP path. A tail response is
    // combined with the prefix only when its strong validator is unchanged.
    internal static async Task<DirectMediaFacts?> ReadAsync(SecureHttpClient http, Uri url, MediaRequestContext ctx,
        ProbeResult probe, byte[] start, int maxBytes, CancellationToken budget, CancellationToken ct)
    {
        if (Read(start, probe.ContentLength) is { } facts) return facts;
        if (probe.StrongETag is null || probe.ContentLength is not long total
            || TailOffset(start, total, maxBytes) is not long offset) return null;
        try
        {
            byte[]? tail = await http.ReadBoundedRangeAsync(url, ctx, probe, offset, maxBytes, budget).ConfigureAwait(false);
            return tail is null ? null : ReadTail(tail);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (MediaResolverException) { return null; }
    }

    internal static DirectMediaFacts? ReadTail(ReadOnlySpan<byte> tail)
    {
        while (TryBox(tail, out string type, out _, out int size))
        {
            if (type == "moov") return Read(tail[..size]);
            // A bounded tail may begin with another small media box. Skip its
            // declared extent; never search an unbounded mdat payload for moov.
            if (type is not ("free" or "skip" or "wide" or "mdat")) return null;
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
        HdrKind? hdr = null;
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
                if (!ReadTrack(body, out string? handler, out string? format, out int? w, out int? h,
                    out bool protectedTrack, out long? trackChunk, out HdrKind? trackHdr)) return null;
                encrypted |= protectedTrack;
                if (trackChunk is long chunk && (maxChunk is null || chunk > maxChunk)) maxChunk = chunk;
                if (handler == "vide" && !video)
                {
                    video = true;
                    width = w;
                    height = h;
                    videoCodec = CodecInfo.NormalizeVideo(format);
                    hdr = trackHdr;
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
            CompleteFileCandidate: complete, MaxChunkOffset: maxChunk, Fragmented: fragmented, Hdr: hdr) : null;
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
        out int? width, out int? height, out bool encrypted, out long? maxChunkOffset, out HdrKind? hdr)
    {
        handler = format = null;
        width = height = null;
        encrypted = false;
        maxChunkOffset = null;
        hdr = null;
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
            if (!TryBox(descriptions, out string entry, out ReadOnlySpan<byte> entryBody, out int size)) return false;
            format ??= entry;
            encrypted |= entry is "encv" or "enca";
            if (i == 0 && handler == "vide") hdr = VideoDynamicRange(entry, entryBody);
            descriptions = descriptions[size..];
        }
        maxChunkOffset = MaxChunkOffset(stbl);
        return true;
    }

    private static HdrKind? VideoDynamicRange(string format, ReadOnlySpan<byte> sampleEntry)
    {
        HdrKind? hdr = format.StartsWith("dvh", StringComparison.OrdinalIgnoreCase) ? HdrKind.DolbyVision : null;
        if (sampleEntry.Length < 78) return hdr; // VisualSampleEntry children start after 78 payload bytes.
        ReadOnlySpan<byte> children = sampleEntry[78..];
        while (TryBox(children, out string type, out ReadOnlySpan<byte> body, out int size))
        {
            if (type == "colr" && body.Length >= 8
                && (body[..4].SequenceEqual("nclx"u8) || body[..4].SequenceEqual("nclc"u8)))
            {
                // ISO/IEC 14496-12 colour_information_box: transfer 16 is PQ and 18 is HLG.
                hdr = BinaryPrimitives.ReadUInt16BigEndian(body[6..8]) switch
                {
                    16 => HdrKind.Hdr10,
                    18 => HdrKind.Hlg,
                    _ => hdr
                };
            }
            children = children[size..];
        }
        return hdr;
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
