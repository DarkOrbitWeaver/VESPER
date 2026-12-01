namespace Vesper.Engine;

internal static class Mp4Clip
{
    internal static void Apply(IReadOnlyList<DemuxedTrack> tracks, MediaTimeRange range, CancellationToken ct)
    {
        // Packet copying and edit-list clipping do not depend on the video codec.
        // Admit only codecs already supported by the native MP4 demuxer/muxer.
        if (!range.IsValid || tracks.Count is < 1 or > 2
            || tracks.Count(track => track.Kind == TrackKind.Video) > 1
            || tracks.Count(track => track.Kind == TrackKind.Audio) > 1
            || tracks.Any(track => track.Kind switch
            {
                TrackKind.Video => track.Codec is not ("h264" or "h265" or "av1" or "vp9"),
                TrackKind.Audio => track.Codec != "aac",
                _ => true
            }))
            throw new MediaContainerException("This MP4 clip needs supported video and/or AAC audio tracks.");

        long from = TimeSpan.FromSeconds(range.StartSeconds).Ticks;
        long to = TimeSpan.FromSeconds(range.EndSeconds).Ticks;
        if (to <= from)
            throw new MediaContainerException("The selected time range is too short.");

        try
        {
            foreach (DemuxedTrack track in tracks)
                TrimTrack(track, from, to, ct);
        }
        catch (OverflowException)
        {
            throw new MediaContainerException("A source MP4 timestamp is too large for the selected range.");
        }
    }

    // Single-track fragmented clips already contain only the selected whole segments.
    // Preserve their packets and composition offsets, but discard the original timeline.
    internal static void RebaseSegmentTrack(DemuxedTrack track, MediaTimeRange range, CancellationToken ct)
    {
        if (!range.IsValid || track.SourceContainer != "mp4" || track.Timescale == 0 || track.Samples.Count == 0
            || track.Kind == TrackKind.Video && !track.Samples[0].Key
            || track.EditList is { } edits && (edits.Count != 1
                || edits[0] is not { MediaRateInteger: 1, MediaRateFraction: 0, MediaTime: >= 0 }))
            throw new MediaContainerException("The selected segments have no supported independent MP4 timeline.");
        long decodeStart = track.Samples[0].Dts;
        long first = long.MaxValue, end = long.MinValue;
        long maxDuration = 0;
        foreach (var sample in track.Samples)
        {
            ct.ThrowIfCancellationRequested();
            long pts = checked(sample.Dts + sample.CtsOffset);
            first = Math.Min(first, pts);
            end = Math.Max(end, checked(pts + sample.Duration));
            maxDuration = Math.Max(maxDuration, sample.Duration);
        }
        first = Math.Max(first, track.EditMediaTime);
        if (first < decodeStart || end <= first
            || Math.Abs((double)(end - first) / track.Timescale - (range.EndSeconds - range.StartSeconds))
                > Math.Max(.1, 2.0 * maxDuration / track.Timescale))
            throw new MediaContainerException("The selected segment samples disagree with the requested segment window.");
        for (int i = 0; i < track.Samples.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sample = track.Samples[i];
            sample.Dts -= decodeStart;
            track.Samples[i] = sample;
        }
        track.EditMediaTime = first - decodeStart;
        track.EditMovieTimescale = track.Timescale;
        track.EditList = [new Mp4EditListEntry((ulong)(end - first), track.EditMediaTime, 1, 0)];
    }

    private static void TrimTrack(DemuxedTrack track, long from, long to, CancellationToken ct)
    {
        const uint movieScale = (uint)TimeSpan.TicksPerSecond;
        if (track.SourceContainer != "mp4" || track.Timescale == 0 || track.Samples.Count == 0)
            throw new MediaContainerException("The selected MP4 track has no usable timeline.");
        if (track.Kind == TrackKind.Audio && (track.CodecPrivate is not { Length: >= 2 } config || config[0] >> 3 != 2))
            throw new MediaContainerException("The selected MP4 audio isn't AAC-LC and can't be trimmed by copying its packets.");

        long origin = track.EditMediaTime;
        if (track.EditList is { } edits)
        {
            if (edits.Count != 1 || edits[0] is not { MediaRateInteger: 1, MediaRateFraction: 0, MediaTime: >= 0 } edit
                || track.EditMovieTimescale == 0 || (Int128)to * track.EditMovieTimescale > (Int128)edit.SegmentDuration * movieScale)
                throw new MediaContainerException("The selected range doesn't fit the source MP4 edit.");
            origin = edit.MediaTime;
        }

        long start = checked(origin + (long)((Int128)from * track.Timescale / movieScale));
        long end = checked(origin + (long)(((Int128)to * track.Timescale + movieScale - 1) / movieScale));
        int first = -1, last = -1;
        long earliest = long.MaxValue, latest = long.MinValue;
        List<TrackSample> samples = track.Samples;
        for (int i = 0; i < samples.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            TrackSample sample = samples[i];
            long pts = checked(sample.Dts + sample.CtsOffset);
            long next = checked(pts + sample.Duration);
            if (pts >= end || next <= start || sample.Duration <= 0) continue;
            if (first < 0) first = i;
            last = i;
            earliest = Math.Min(earliest, pts);
            latest = Math.Max(latest, next);
        }
        if (first < 0 || earliest > start || latest < end)
            throw new MediaContainerException("The selected range extends outside one of the MP4 tracks.");

        // Keep video from the preceding sync sample, and one AAC packet for decoder overlap.
        if (track.Kind == TrackKind.Video)
        {
            while (first > 0 && (!samples[first].Key || samples[first].Dts > start)) first--;
            if (!samples[first].Key)
                throw new MediaContainerException("The clip has no preceding keyframe.");
        }
        else if (first > 0) first--;

        long decodeStart = samples[first].Dts;
        if (decodeStart > start)
            throw new MediaContainerException("The clip has no usable decoding start.");
        var selected = new List<TrackSample>(last - first + 1);
        for (int i = first; i <= last; i++)
        {
            ct.ThrowIfCancellationRequested();
            TrackSample sample = samples[i];
            sample.Dts -= decodeStart;
            selected.Add(sample);
        }

        track.Samples = selected;
        track.EditMediaTime = start - decodeStart;
        track.EditMovieTimescale = movieScale;
        track.EditList = [new Mp4EditListEntry((ulong)(to - from), track.EditMediaTime, 1, 0)];
    }
}
