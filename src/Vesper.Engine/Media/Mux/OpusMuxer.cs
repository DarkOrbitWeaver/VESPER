using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Vesper.Engine;

/// <summary>Copies unlaced Opus packets into Ogg, preserving OpusHead pre-skip and channel mapping.</summary>
internal static class OpusMuxer
{
    // Keep decoder preroll and express the audible interval with Ogg granules.
    internal static void Clip(DemuxedTrack track, Stream source, MediaTimeRange range, CancellationToken ct)
    {
        if (!range.IsValid || track is not { Kind: TrackKind.Audio, Codec: "opus", Timescale: > 0 }
            || track.HasLacing || track.Samples.Count == 0 || track.EditList is not null || track.EditMediaTime != 0
            || track.CodecPrivate is not { Length: >= 19 } head || !head.AsSpan(0, 8).SequenceEqual("OpusHead"u8)
            || head[8] != 1 || head[9] == 0)
            throw new MediaContainerException("The selected Opus track has no supported complete packet timeline.");
        int initialSkip = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(10));
        long firstTime = track.Samples[0].Dts;
        long start = checked(initialSkip + (long)Math.Round(range.StartSeconds * 48_000));
        long end = checked(initialSkip + (long)Math.Round(range.EndSeconds * 48_000));
        if (end <= start) throw new MediaContainerException("The selected Opus range is too short.");
        long cursor = 0, selectedStart = 0, finalEnd = 0, audibleEnd = 0;
        int first = -1, last = -1, finalPacketDuration = 0;
        Span<byte> toc = stackalloc byte[2];
        for (int i = 0; i < track.Samples.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sample = track.Samples[i];
            if (sample.Size is < 1 or > 61_440 || sample.Offset < 0 || sample.Offset > source.Length - sample.Size
                || sample.CtsOffset != 0 || sample.Dts < firstTime
                || Int128.Abs(((Int128)sample.Dts - firstTime) * 48_000 - (Int128)cursor * track.Timescale) > (Int128)track.Timescale * 96)
                throw new MediaContainerException("The selected Opus packet timeline has gaps or invalid positions.");
            source.Position = sample.Offset;
            int read = Math.Min(sample.Size, 2); source.ReadExactly(toc[..read]);
            int duration = PacketSamples(toc[..read]);
            int padding = EndPaddingSamples(sample, duration, i == track.Samples.Count - 1);
            long next = checked(cursor + duration);
            if (first < 0 || cursor <= Math.Max(0, start - 3840)) { first = i; selectedStart = cursor; }
            if (cursor < end) { last = i; finalEnd = next; finalPacketDuration = duration; }
            audibleEnd = next - padding;
            cursor = next;
        }
        long skip = start - selectedStart, endPadding = finalEnd - end;
        if (first < 0 || last < first || end > audibleEnd || skip is < 0 or > ushort.MaxValue
            || endPadding < 0 || endPadding >= finalPacketDuration)
            throw new MediaContainerException("The selected range extends outside the Opus audio timeline.");
        var selected = track.Samples.GetRange(first, last - first + 1);
        var tail = selected[^1];
        tail.DiscardPaddingNs = (long)(((Int128)endPadding * 1_000_000_000 + 24_000) / 48_000);
        selected[^1] = tail;
        byte[] clippedHead = (byte[])head.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(clippedHead.AsSpan(10), (ushort)skip);
        track.CodecPrivate = clippedHead;
        track.Samples = selected;
    }

    internal static async Task<string> WriteAsync(DemuxedTrack track, Stream source, Stream output,
        MediaMergeMetadata? metadata, MediaThumbnail? cover, CancellationToken ct)
    {
        if (track.Kind != TrackKind.Audio || track.Codec != "opus" || track.HasLacing || track.Samples.Count == 0
            || track.CodecPrivate is not { Length: >= 19 } head || !head.AsSpan(0, 8).SequenceEqual("OpusHead"u8)
            || head[8] != 1 || head[9] == 0)
            throw new MediaContainerException("This source does not expose complete, unlaced Opus packets.");
        uint serial = 0x56535052;
        using var digest = SHA256.Create();
        using var hashed = new CryptoStream(output, digest, CryptoStreamMode.Write, leaveOpen: true);
        uint sequence = await OggAudioMetadataWriter.WriteHeaderPacketAsync(hashed, head, serial, 0, true, ct).ConfigureAwait(false);
        sequence = await OggAudioMetadataWriter.WriteHeaderPacketAsync(hashed,
            OggAudioMetadataWriter.OpusComments(metadata, cover), serial, sequence, false, ct).ConfigureAwait(false);
        long granule = 0;
        int packetCount = 0;
        var packets = new List<byte[]>(50);
        int laces = 0, bytes = 0, samplesOnPage = 0;
        void Flush(bool final)
        {
            if (packets.Count == 0) return;
            byte[] page = new byte[27 + laces + bytes];
            "OggS"u8.CopyTo(page); page[5] = final ? (byte)4 : (byte)0;
            BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6), granule);
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), serial);
            BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18), sequence++);
            page[26] = (byte)laces;
            int lace = 27, payload = 27 + laces;
            foreach (byte[] packet in packets)
            {
                int remaining = packet.Length;
                while (remaining >= 255) { page[lace++] = 255; remaining -= 255; }
                page[lace++] = (byte)remaining;
                packet.CopyTo(page, payload); payload += packet.Length;
            }
            OggAudioMetadataWriter.WriteChecksum(page);
            hashed.Write(page);
            packets.Clear(); laces = bytes = samplesOnPage = 0;
        }
        for (int i = 0; i < track.Samples.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sample = track.Samples[i];
            if (sample.Size is < 1 or > 61_440 || sample.Offset < 0 || sample.Offset > source.Length - sample.Size)
                throw new MediaContainerException("An Opus packet has an invalid size or position.");
            byte[] packet = new byte[sample.Size]; source.Position = sample.Offset; source.ReadExactly(packet);
            int duration = PacketSamples(packet);
            bool final = i == track.Samples.Count - 1;
            int padding = EndPaddingSamples(sample, duration, final);
            int packetLaces = packet.Length / 255 + 1;
            if (laces + packetLaces > 255 || bytes + packet.Length > 65025 || samplesOnPage >= 48000) Flush(false);
            packets.Add(packet); laces += packetLaces; bytes += packet.Length; samplesOnPage += duration;
            granule = checked(granule + duration - padding); packetCount++;
            if (final) Flush(true);
        }
        if (granule <= BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(10)))
            throw new MediaContainerException("Opus pre-skip consumes the entire output.");
        await hashed.FlushFinalBlockAsync(ct).ConfigureAwait(false);
        output.Position = 0;
        OggAudioMetadataWriter.ValidateOpus(output, packetCount, granule);
        return Convert.ToHexString(digest.Hash!);
    }

    internal static int EndPaddingSamples(TrackSample sample, int duration, bool final)
    {
        long nanoseconds = sample.DiscardPaddingNs;
        if (nanoseconds == 0) return 0;
        if (!final || nanoseconds < 0)
            throw new MediaContainerException("This Opus output can only preserve padding at the end of the last packet.");
        Int128 samples = ((Int128)nanoseconds * 48_000 + 500_000_000) / 1_000_000_000;
        if (samples > duration) throw new MediaContainerException("Opus padding exceeds the packet duration.");
        return (int)samples;
    }

    internal static int PacketSamples(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty) throw new MediaContainerException("Empty Opus packet.");
        int configuration = packet[0] >> 3;
        int size = configuration >= 16 ? 120 << (configuration & 3)
            : configuration >= 12 ? 480 << (configuration & 1)
            : (configuration & 3) == 3 ? 2880 : 480 << (configuration & 3);
        int count = (packet[0] & 3) switch
        {
            0 => 1, 1 or 2 => 2,
            _ => packet.Length >= 2 ? packet[1] & 63 : 0
        };
        int samples = size * count;
        if (count == 0 || samples > 5760) throw new MediaContainerException("Invalid Opus packet duration.");
        return samples;
    }
}
