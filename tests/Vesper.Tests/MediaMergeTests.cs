using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using VESPER;
using Vesper.Engine;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Formats;
using Vesper.MediaResolver.Models;
using Xunit;
using Xunit.Abstractions;

namespace Vesper.Tests;

/// <summary>
/// Native remux coverage using the checked-in CC0 synthetic fixtures (real H.264/AAC/VP9/Opus bitstreams) plus
/// mutated copies for adversarial input. Every merge is re-read and compared sample-by-sample with its sources.
/// </summary>
[Collection("Process handle checks")]
public sealed class MediaMergeTests
{
    // Opt-in scale for the same fixture workload; keep normal regressions small.
    private static readonly int BenchmarkDurationSeconds =
        int.TryParse(Environment.GetEnvironmentVariable("VESPER_BENCHMARK_DURATION_SECONDS"), out int seconds)
            && seconds is >= 600 and <= 15000 ? seconds : 600;
    private readonly ITestOutputHelper _output;

    public MediaMergeTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void Direct_track_work_interleaves_audio_and_video_and_skips_committed_extents()
    {
        long chunk = MergeTransfer.ChunkBytes;
        var plan = new MediaMergePlan
        {
            OutputContainer = "mp4", RequireAudio = true, RequireVideo = true,
            Tracks = [
                new MergeTrack("video", "video", "https://example.test/video", 100 * chunk, "mp4", "h264", "v"),
                new MergeTrack("audio", "audio", "https://example.test/audio", chunk, "m4a", "aac", "a")
            ]
        };
        var saved = new ExtentSet();
        saved.Add(new Vesper.Engine.ByteRange(0, chunk));
        saved.Add(new Vesper.Engine.ByteRange(100 * chunk, 100 * chunk + 1024));
        var first = MergeTransfer.TrackWork(plan, saved).Take(4).ToArray();
        Assert.Equal((0, chunk, 2 * chunk), first[0]);
        Assert.Equal((1, 100 * chunk + 1024, 101 * chunk), first[1]);
        Assert.Equal((0, 2 * chunk, 3 * chunk), first[2]);
        Assert.Equal((0, 3 * chunk, 4 * chunk), first[3]);
        Assert.Equal(plan.TotalBytes - saved.TotalBytes, MergeTransfer.TrackWork(plan, saved).Sum(w => w.End - w.Start));
    }

    [Fact]
    public void MediaTimeRange_RequiresFullContinuousCoverage()
    {
        var range = new MediaTimeRange(0.5, 2.5);

        Assert.False(range.TrySelect([1, 1], out _, out _, out _, out _));
        Assert.False(new MediaTimeRange(1.5, 2.5).TrySelect([1, 1], new double?[] { 0, 2 }, out _, out _, out _, out _));
        Assert.True(new MediaTimeRange(1.1, 1.8).TrySelect([1, 1, 1],
            out int first, out int count, out double actualStart, out double actualEnd));
        Assert.Equal(1, first);
        Assert.Equal(1, count);
        Assert.Equal(1, actualStart);
        Assert.Equal(2, actualEnd);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LocalMp4Clip_PreservesSelectedTracksAndRefusesOutOfRange(bool muxed, bool outside)
    {
        await using var server = new FaultServer();
        byte[] video = Fixture("video-only.mp4");
        byte[] audio = AacFmp4();
        using var videoSource = new MemoryStream(video);
        using var audioSource = new MemoryStream(audio);
        DemuxedTrack sourceVideo = Track(videoSource, TrackKind.Video);
        DemuxedTrack sourceAudio = Track(audioSource, TrackKind.Audio);
        server.Extra["/clip/video.mp4"] = video;
        server.Extra["/clip/audio.m4a"] = audio;
        using var combined = new MemoryStream();
        MediaMerger.Merge([(sourceVideo, videoSource), (sourceAudio, audioSource)], "mp4", combined, default);
        server.Extra["/clip/muxed.mp4"] = combined.ToArray();
        await server.StartAsync();
        using var h = new Harness();

        var plan = new MediaMergePlan
        {
            Version = muxed ? 3 : 1,
            OutputContainer = "mp4",
            RequireAudio = true,
            RequireVideo = true,
            ClipRange = new MediaTimeRange(0.25, outside ? 2 : 0.7),
            Tracks = muxed
                ? [new MergeTrack("muxed", "combined", server.Url("/clip/muxed.mp4"), combined.Length, "mp4", "h264", "complete")]
                :
                [
                    new MergeTrack("video", "video", server.Url("/clip/video.mp4"), video.Length, "mp4", "h264", "video"),
                    new MergeTrack("audio", "audio", server.Url("/clip/audio.m4a"), audio.Length, "m4a", "aac", "audio")
                ]
        };
        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "clip.mp4",
            Kind: JobKind.Merge, MediaPlanJson: plan.ToJson()));
        Assert.True(added.Ok, added.Message);
        JobSnapshot done = await h.WaitAsync(added.JobId, job => job.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        if (outside)
        {
            Assert.Equal(JobState.NeedsAttention, done.State);
            Assert.Null(done.FinalPath);
            Assert.Equal(plan.TotalBytes, done.CommittedBytes);
            Assert.Equal(server.Extra["/clip/muxed.mp4"], await File.ReadAllBytesAsync(done.PartialPath));
            return;
        }

        Assert.True(done.State == JobState.Completed, $"{done.State} {done.Reason}: {done.Message}");
        using var output = File.OpenRead(done.FinalPath!);
        List<DemuxedTrack> tracks = MediaMerger.Demux(output, output.Length, default);
        Assert.Equal(new[] { "h264", "aac" }, tracks.Select(track => track.Codec));
        Assert.True(tracks[0].Samples[0].Key);
        Assert.True(tracks[1].Samples.Count < sourceAudio.Samples.Count);
        Assert.All(tracks, track =>
        {
            Mp4EditListEntry edit = Assert.Single(track.EditList!);
            Assert.Equal(0.45, edit.SegmentDuration / (double)track.EditMovieTimescale, 7);
            Assert.True(edit.MediaTime > 0);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectM4aClipDownloadsCompleteSourceAndPublishesOnlyTheRange(bool outside)
    {
        await using var server = new FaultServer();
        byte[] audio = AacFmp4();
        using var source = new MemoryStream(audio);
        DemuxedTrack full = Track(source, TrackKind.Audio);
        server.Extra["/clip/direct-audio.m4a"] = audio;
        await server.StartAsync();
        using var h = new Harness();
        var range = new MediaTimeRange(0.25, outside ? 2 : 0.7);
        AddResult added = h.Engine.Add(new AddRequest(server.Url("/clip/direct-audio.m4a"), FileName: "clip.m4a",
            Kind: JobKind.Http, MediaProvider: "fixture", MediaPlanJson: JsonSerializer.Serialize(range),
            Output: MediaOutput.M4a));
        Assert.True(added.Ok, added.Message);
        JobSnapshot done = await h.WaitAsync(added.JobId, job => job.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        if (outside)
        {
            Assert.Equal(JobState.NeedsAttention, done.State);
            Assert.Null(done.FinalPath);
            Assert.Equal(audio, await File.ReadAllBytesAsync(done.PartialPath));
            return;
        }
        Assert.True(done.State == JobState.Completed, $"{done.State} {done.Reason}: {done.Message}");
        using var output = File.OpenRead(done.FinalPath!);
        DemuxedTrack track = Assert.Single(MediaMerger.Demux(output, output.Length, default));
        Assert.Equal("aac", track.Codec);
        Assert.True(track.Samples.Count < full.Samples.Count);
        Mp4EditListEntry edit = Assert.Single(track.EditList!);
        Assert.Equal(0.45, edit.SegmentDuration / (double)track.EditMovieTimescale, 7);
    }

    [Fact]
    public async Task LocalM4aAudioClip_PublishesOnlyTheSelectedAacPackets()
    {
        await using var server = new FaultServer();
        byte[] audio = AacFmp4();
        using var source = new MemoryStream(audio);
        DemuxedTrack sourceTrack = Track(source, TrackKind.Audio);
        server.Extra["/clip/audio.m4a"] = audio;
        await server.StartAsync();
        using var h = new Harness();

        var plan = new MediaMergePlan
        {
            OutputContainer = "m4a",
            RequireAudio = true,
            ClipRange = new MediaTimeRange(0.25, 0.7),
            Tracks = [new MergeTrack("audio", "aac", server.Url("/clip/audio.m4a"), audio.Length,
                "m4a", "aac", "audio-aac")]
        };
        Assert.True(plan.CanClipLocalMp4);
        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "clip.m4a",
            Kind: JobKind.Merge, MediaPlanJson: plan.ToJson()));
        Assert.True(added.Ok, added.Message);

        JobSnapshot done = await h.WaitAsync(added.JobId,
            job => job.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);

        Assert.True(done.State == JobState.Completed, $"{done.State} {done.Reason}: {done.Message}");
        using var output = File.OpenRead(done.FinalPath!);
        DemuxedTrack clipped = Assert.Single(MediaMerger.Demux(output, output.Length, default));
        Assert.Equal("aac", clipped.Codec);
        Assert.True(clipped.Samples.Count < sourceTrack.Samples.Count);
        Mp4EditListEntry edit = Assert.Single(clipped.EditList!);
        Assert.Equal(0.45, edit.SegmentDuration / (double)clipped.EditMovieTimescale, 7);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OpusClipCopiesRequestedAudibleRange(bool merge, bool outside)
    {
        await using var server = new FaultServer();
        byte[] source = Fixture("quiet-track.webm");
        server.Extra["/clip/opus.webm"] = source;
        await server.StartAsync();
        using var h = new Harness();
        var range = new MediaTimeRange(.12, outside ? 2 : .35);
        string url = server.Url("/clip/opus.webm");
        string json = merge ? new MediaMergePlan
        {
            OutputContainer = "webm", RequireAudio = true, OutputRange = range,
            Tracks = [new MergeTrack("audio", "opus", url, source.Length, "webm", "opus", "opus-source")]
        }.ToJson() : JsonSerializer.Serialize(range);
        var added = h.Engine.Add(new AddRequest(url, FileName: "clip.webm",
            Kind: merge ? JobKind.Merge : JobKind.Http, MediaProvider: "fixture",
            MediaPlanJson: json, Output: MediaOutput.Opus));
        Assert.True(added.Ok, added.Message);
        var done = await h.WaitAsync(added.JobId, job => job.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        if (outside)
        {
            Assert.Equal(JobState.NeedsAttention, done.State);
            Assert.Null(done.FinalPath);
            return;
        }
        Assert.True(done.State == JobState.Completed, $"{done.State} {done.Reason}: {done.Message}");
        Assert.EndsWith(".opus", done.FinalPath);
        using var output = File.OpenRead(done.FinalPath!);
        var timeline = RawAudioTimeline.Read(output, done.FileName, default);
        Assert.Equal(.23, timeline.DurationSeconds, 5);
    }

    [Fact]
    public async Task DirectMp4ClipDoesNotRequireAProviderByteIdentity()
    {
        await using var server = new FaultServer();
        using var video = new MemoryStream(Fixture("video-only.mp4"));
        using var audio = new MemoryStream(AacFmp4());
        using var combined = new MemoryStream();
        MediaMerger.Merge([(Track(video, TrackKind.Video), video), (Track(audio, TrackKind.Audio), audio)], "mp4", combined, default);
        server.Extra["/clip/direct.mp4"] = combined.ToArray();
        await server.StartAsync();
        using var h = new Harness();
        var added = h.Engine.Add(new AddRequest(server.Url("/clip/direct.mp4"), FileName: "clip.mp4",
            MediaProvider: "fixture", MediaPlanJson: DirectMediaPlan.Mp4Clip(new MediaTimeRange(.25, .7), true)));
        Assert.True(added.Ok, added.Message);
        var done = await h.WaitAsync(added.JobId, job => job.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        Assert.True(done.State == JobState.Completed, $"{done.State} {done.Reason}: {done.Message}");
        using var output = File.OpenRead(done.FinalPath!);
        var tracks = MediaMerger.Demux(output, output.Length, default);
        Assert.Equal(2, tracks.Count);
        Assert.All(tracks, t => Assert.Equal(.45, Assert.Single(t.EditList!).SegmentDuration / (double)t.EditMovieTimescale, 7));
    }

    [Fact]
    public void SingleTrackSegmentClipRebasesLateTimestampsWithoutChangingPackets()
    {
        using var source = new MemoryStream(Fixture("video-only.mp4"));
        var track = Track(source, TrackKind.Video);
        long offset = 12L * track.Timescale;
        long first = track.Samples.Min(s => s.Dts + s.CtsOffset);
        long last = track.Samples.Max(s => s.Dts + s.CtsOffset + s.Duration);
        var expected = track.Samples.Select(s => (s.Offset, s.Size, s.CtsOffset, s.Duration)).ToArray();
        for (int i = 0; i < track.Samples.Count; i++)
        {
            var sample = track.Samples[i];
            sample.Dts += offset;
            track.Samples[i] = sample;
        }
        double duration = (last - first) / (double)track.Timescale;
        Mp4Clip.RebaseSegmentTrack(track, new MediaTimeRange(12, 12 + duration), default);
        Assert.Equal(0, track.Samples[0].Dts);
        Assert.Equal(expected, track.Samples.Select(s => (s.Offset, s.Size, s.CtsOffset, s.Duration)).ToArray());
        Assert.Equal(duration, Assert.Single(track.EditList!).SegmentDuration / (double)track.EditMovieTimescale, 7);
        using var output = new MemoryStream();
        MediaMerger.Merge([(track, source)], "mp4", output, default);
        var actual = MediaMerger.Demux(output, output.Length, default);
        Assert.Equal(duration, Assert.Single(actual).DurationSeconds, 3);
    }

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Media", name));
    private static byte[] AacFmp4() => [.. Fixture("audio-init.mp4"), .. Fixture("audio-1.m4s")];
    private static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=");

    private static DemuxedTrack Repeat(DemuxedTrack source, int count)
    {
        var repeated = new DemuxedTrack
        {
            Kind = source.Kind,
            Codec = source.Codec,
            SourceContainer = source.SourceContainer,
            Timescale = source.Timescale,
            Mp4SampleEntry = source.Mp4SampleEntry,
            CodecPrivate = source.CodecPrivate,
            MatroskaCodecId = source.MatroskaCodecId,
            MatroskaSettings = source.MatroskaSettings,
            Width = source.Width,
            Height = source.Height,
            Channels = source.Channels,
            SampleRate = source.SampleRate,
            BitDepth = source.BitDepth,
            CodecDelayNs = source.CodecDelayNs,
            SeekPreRollNs = source.SeekPreRollNs,
            DefaultDurationNs = source.DefaultDurationNs,
            Language = source.Language,
            EditMediaTime = source.EditMediaTime,
            EditMovieTimescale = source.EditMovieTimescale,
            EditList = source.EditList?.Select(edit => edit with
            {
                SegmentDuration = checked(edit.SegmentDuration * (ulong)count)
            }).ToList(),
            Samples = new List<TrackSample>(checked(source.Samples.Count * count))
        };
        long duration = source.DurationTicks;
        for (int repeat = 0; repeat < count; repeat++)
        {
            long offset = checked(duration * repeat);
            foreach (TrackSample sample in source.Samples)
            {
                TrackSample copy = sample;
                copy.Dts = checked(copy.Dts + offset);
                repeated.Samples.Add(copy);
            }
        }
        return repeated;
    }

    private static int RepeatsFor(DemuxedTrack track) =>
        Math.Max(1, (int)Math.Ceiling(BenchmarkDurationSeconds / track.DurationSeconds));

    [Fact]
    [Trait("Category", "MediaBenchmark")]
    public async Task Measure_large_local_remux_paths()
    {
        // Repeated checked-in samples create a long remux workload without network or transcoding.
        string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string outputFolder = Path.Combine(tempRoot, "vesper-media-benchmark-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outputFolder);

        try
        {
            var disk = new DriveInfo(Path.GetPathRoot(outputFolder)!);
            _output.WriteLine($"fixture-duration-seconds={BenchmarkDurationSeconds}; repeated encoded packets; warm-cache benchmark, no transcoding");
            _output.WriteLine($"environment: os={RuntimeInformation.OSDescription}; runtime={Environment.Version}; processors={Environment.ProcessorCount}; available-memory={GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024)} MiB; disk-free={disk.AvailableFreeSpace / (1024 * 1024)} MiB");

            string fixtureFolder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Media");
            string videoPath = Path.Combine(fixtureFolder, "video-only.mp4");
            string webmPath = Path.Combine(fixtureFolder, "muxed.webm");
            string audioPath = Path.Combine(outputFolder, "audio.mp4");
            File.WriteAllBytes(audioPath, AacFmp4());

            using var mp4VideoSource = new FileStream(videoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
                FileOptions.SequentialScan);
            DemuxedTrack mp4Video = Track(mp4VideoSource, TrackKind.Video);
            using var mp4AudioSource = new FileStream(audioPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
                FileOptions.SequentialScan);
            DemuxedTrack mp4Audio = Track(mp4AudioSource, TrackKind.Audio);
            var mp4Inputs = new List<(DemuxedTrack Track, Stream Source)>
            {
                (Repeat(mp4Video, RepeatsFor(mp4Video)), mp4VideoSource),
                (Repeat(mp4Audio, RepeatsFor(mp4Audio)), mp4AudioSource)
            };

            using var webmSource = new FileStream(webmPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
                FileOptions.SequentialScan);
            List<DemuxedTrack> webmTracks = MediaMerger.Demux(webmSource, webmSource.Length, default);
            DemuxedTrack webmVideo = webmTracks.Single(track => track.Kind == TrackKind.Video);
            DemuxedTrack webmAudio = webmTracks.Single(track => track.Kind == TrackKind.Audio);
            var webmInputs = new List<(DemuxedTrack Track, Stream Source)>
            {
                (Repeat(webmVideo, RepeatsFor(webmVideo)), webmSource),
                (Repeat(webmAudio, RepeatsFor(webmAudio)), webmSource)
            };

            using var mkvAudioSource = new FileStream(webmPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
                FileOptions.SequentialScan);
            DemuxedTrack mkvAudio = Track(mkvAudioSource, TrackKind.Audio);
            var mkvInputs = new List<(DemuxedTrack Track, Stream Source)>
            {
                (Repeat(mp4Video, RepeatsFor(mp4Video)), mp4VideoSource),
                (Repeat(mkvAudio, RepeatsFor(mkvAudio)), mkvAudioSource)
            };

            await MeasureRemux("mp4", mp4Inputs, outputFolder);
            await MeasureRemux("webm", webmInputs, outputFolder);
            await MeasureRemux("mkv", mkvInputs, outputFolder);
        }
        finally
        {
            string fullOutputFolder = Path.GetFullPath(outputFolder).TrimEnd(Path.DirectorySeparatorChar);
            if (!fullOutputFolder.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(fullOutputFolder).StartsWith("vesper-media-benchmark-", StringComparison.Ordinal))
                throw new IOException($"Refusing to remove an unexpected benchmark directory: {fullOutputFolder}");
            Directory.Delete(fullOutputFolder, recursive: true);
        }
    }

    [Theory]
    [InlineData("hls")]
    [InlineData("dash")]
    public async Task Clear_init_and_next_rendition_overlap_without_reordering_output(string protocol)
    {
        await using var server = new FaultServer();
        await server.StartAsync();
        MediaMergePlan plan = CreateSegmentedPlan(server, protocol);
        var firstVideo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstAudio = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int initOverlapped = 0, trackOverlapped = 0;
        server.BeforeResponse = async (path, ct) =>
        {
            if (path.EndsWith("/video/av-1.m4s", StringComparison.Ordinal)) firstVideo.TrySetResult();
            if (path.EndsWith("/audio/av-1.m4s", StringComparison.Ordinal)) firstAudio.TrySetResult();
            if (path.EndsWith("/video/av-init.mp4", StringComparison.Ordinal))
            {
                try { await firstVideo.Task.WaitAsync(TimeSpan.FromSeconds(3), ct); Interlocked.Exchange(ref initOverlapped, 1); }
                catch (TimeoutException) { }
            }
            if (path.EndsWith("/video/av-3.m4s", StringComparison.Ordinal))
            {
                try { await firstAudio.Task.WaitAsync(TimeSpan.FromSeconds(3), ct); Interlocked.Exchange(ref trackOverlapped, 1); }
                catch (TimeoutException) { }
            }
        };
        using var harness = new Harness(tweak: options =>
        {
            options.MaxConnectionsPerHost = 4;
            options.MaxConnectionsPerJob = 4;
        });
        AddResult added = harness.Engine.Add(new AddRequest(plan.Tracks[0].Url,
            FileName: "overlap.mp4", Kind: JobKind.Merge, MediaPlanJson: plan.ToJson()));
        Assert.True(added.Ok, added.Message);
        JobSnapshot done = await harness.WaitForStateAsync(added.JobId, JobState.Completed, seconds: 15);
        Assert.Equal(1, initOverlapped);
        Assert.Equal(1, trackOverlapped);
        ValidateSegmentedOutput(done.FinalPath!);
        Assert.Equal(protocol == "hls" ? 10 : 8, server.Requests.Values.Sum(queue => queue.Count));
    }

    [Theory]
    [InlineData("hls")]
    [InlineData("dash")]
    public async Task Cross_track_prefetch_pause_releases_buffers_and_preserves_committed_prefix(string protocol)
    {
        await using var server = new FaultServer();
        await server.StartAsync();
        var plan = CreateSegmentedPlan(server, protocol);
        // Extend each media entity with a valid, ignored MP4 free box to stress
        // large-buffer accounting without changing any decoded sample.
        const int padding = 2 * 1024 * 1024;
        var entities = protocol == "hls" ? server.HlsFiles : server.Extra;
        foreach (string path in entities.Keys.Where(path => path.EndsWith(".m4s", StringComparison.Ordinal)).ToArray())
        {
            byte[] original = entities[path];
            byte[] padded = new byte[original.Length + padding];
            original.CopyTo(padded, 0);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(padded.AsSpan(original.Length, 4), padding);
            "free"u8.CopyTo(padded.AsSpan(original.Length + 4, 4));
            entities[path] = padded;
        }

        var audioStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockedVideo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool hold = true;
        server.BeforeResponse = async (path, ct) =>
        {
            if (path.EndsWith("/audio/av-1.m4s", StringComparison.Ordinal)) audioStarted.TrySetResult();
            if (hold && path.EndsWith("/video/av-3.m4s", StringComparison.Ordinal))
            {
                blockedVideo.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
        };
        using var harness = new Harness(tweak: options =>
        {
            options.MaxConnectionsPerHost = 4;
            options.MaxConnectionsPerJob = 4;
        });
        AddResult added = harness.Engine.Add(new AddRequest(plan.Tracks[0].Url,
            FileName: "cross-track-resume.mp4", Kind: JobKind.Merge, MediaPlanJson: plan.ToJson()));
        Assert.True(added.Ok, added.Message);
        await blockedVideo.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await audioStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var active = harness.Engine.MediaBufferUsage;
        Assert.InRange(active.Slots, 1, SegmentBufferLimiter.MaxRetainedSegments);
        Assert.InRange(active.Bytes, 1, 256L * 1024 * 1024);
        harness.Engine.Pause(added.JobId);
        JobSnapshot paused = await harness.WaitForStateAsync(added.JobId, JobState.Paused, seconds: 15);
        Assert.True(paused.CommittedBytes > 0);
        Assert.Equal((0, 0L), harness.Engine.MediaBufferUsage);
        Assert.Null(paused.FinalPath);
        Assert.Equal(paused.CommittedBytes, new FileInfo(paused.PartialPath).Length);
        hold = false;
        harness.Restart();
        harness.Engine.Resume(added.JobId);
        JobSnapshot done = await harness.WaitForStateAsync(added.JobId, JobState.Completed, seconds: 30);
        Assert.Equal(2, ValidateSegmentedOutput(done.FinalPath!).TrackCount);
        Assert.Equal((0, 0L), harness.Engine.MediaBufferUsage);
    }

    public sealed class LongRenditionFactAttribute : FactAttribute
    {
        public LongRenditionFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("VESPER_LONG_RENDITION_BENCHMARK") != "1")
                Skip = "Set VESPER_LONG_RENDITION_BENCHMARK=1; requires development-only FFmpeg.";
        }
    }

    [LongRenditionFact]
    [Trait("Category", "LongRenditionBenchmark")]
    public async Task Long_independent_renditions_resume_with_bounded_buffers_and_exact_samples()
    {
        const int seconds = 600;
        string root = Path.Combine(Path.GetTempPath(), "vesper-long-renditions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        CancellationToken ct = deadline.Token;
        try
        {
            var assets = new Dictionary<string, (byte[] Init, string Playlist, string[] Names, byte[][] Segments, string Reference)>();
            foreach (string role in new[] { "video", "audio" })
            {
                string folder = Path.Combine(root, role);
                Directory.CreateDirectory(folder);
                var start = new ProcessStartInfo("ffmpeg")
                {
                    WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true, RedirectStandardOutput = true
                };
                foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi", "-i",
                    role == "video" ? "testsrc2=size=320x180:rate=24" : "sine=frequency=880:sample_rate=48000",
                    "-t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) })
                    start.ArgumentList.Add(arg);
                foreach (string arg in role == "video"
                    ? new[] { "-an", "-c:v", "libx264", "-preset", "ultrafast", "-g", "96", "-keyint_min", "96",
                        "-sc_threshold", "0", "-pix_fmt", "yuv420p", "-threads", "2" }
                    : new[] { "-vn", "-c:a", "aac", "-b:a", "96k" })
                    start.ArgumentList.Add(arg);
                foreach (string arg in new[] { "-f", "hls", "-hls_segment_type", "fmp4", "-hls_time", "4",
                    "-hls_list_size", "0", "-hls_playlist_type", "vod", "-hls_fmp4_init_filename", "init.mp4",
                    "-hls_segment_filename", "segment-%04d.m4s", "index.m3u8" })
                    start.ArgumentList.Add(arg);
                using Process process = Process.Start(start)!;
                Task<string> errors = process.StandardError.ReadToEndAsync(ct);
                Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
                try { await process.WaitForExitAsync(ct); }
                finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                Assert.True(process.ExitCode == 0, (await errors) + (await stdout));
                byte[] init = await File.ReadAllBytesAsync(Path.Combine(folder, "init.mp4"), ct);
                string[] paths = Directory.GetFiles(folder, "segment-*.m4s").Order(StringComparer.Ordinal).ToArray();
                Assert.InRange(paths.Length, 140, 160);
                byte[][] segments = new byte[paths.Length][];
                string reference = Path.Combine(folder, "reference.mp4");
                await using (var file = File.Create(reference))
                {
                    await file.WriteAsync(init, ct);
                    for (int i = 0; i < paths.Length; i++)
                    {
                        segments[i] = await File.ReadAllBytesAsync(paths[i], ct);
                        await file.WriteAsync(segments[i], ct);
                    }
                }
                assets.Add(role, (init, await File.ReadAllTextAsync(Path.Combine(folder, "index.m3u8"), ct),
                    paths.Select(path => Path.GetFileName(path)).ToArray(), segments, reference));
            }

            foreach (string protocol in new[] { "hls", "dash" })
            {
                await using var server = new FaultServer();
                await server.StartAsync();
                var tracks = new List<MergeTrack>();
                foreach (var (role, asset) in assets)
                {
                    string prefix = $"/{protocol}/long-rendition/{role}";
                    string url;
                    MergeMediaSource source;
                    var entities = protocol == "hls" ? server.HlsFiles : server.Extra;
                    entities[prefix + "/init.mp4"] = asset.Init;
                    for (int i = 0; i < asset.Names.Length; i++)
                        entities[prefix + "/" + asset.Names[i]] = asset.Segments[i];
                    if (protocol == "hls")
                    {
                        server.HlsPlaylists[prefix + "/index.m3u8"] = asset.Playlist;
                        url = server.Url(prefix + "/index.m3u8");
                        source = new MergeMediaSource("hls", PlaylistUrl: url);
                    }
                    else
                    {
                        url = server.Url("/manifest.mpd");
                        source = new MergeMediaSource("dash", Dash: new DashDownloadPlan
                        {
                            RepresentationId = role + "-long",
                            Initialization = new DashFragment(server.Url(prefix + "/init.mp4")),
                            Fragments = asset.Names.Select(name => new DashFragment(server.Url(prefix + "/" + name))).ToArray(),
                            RequireAudio = role == "audio", RequireVideo = role == "video"
                        });
                    }
                    tracks.Add(new MergeTrack(role, role + "-long", url, 0,
                        role == "video" ? "mp4" : "m4a", role == "video" ? "h264" : "aac", Source: source));
                }
                var plan = new MediaMergePlan { Version = 2, OutputContainer = "mp4", RequireAudio = true,
                    RequireVideo = true, Tracks = tracks };

                int hold = 1;
                var midway = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                server.BeforeResponse = async (path, token) =>
                {
                    if (Volatile.Read(ref hold) == 1 && path.EndsWith("/video/segment-0075.m4s", StringComparison.Ordinal))
                    {
                        midway.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    }
                    else await Task.Delay(10, token);
                };
                using var harness = new Harness(tweak: options =>
                {
                    options.MaxConnectionsPerHost = 4;
                    options.MaxConnectionsPerJob = 4;
                });
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                using var process = Process.GetCurrentProcess();
                process.Refresh();
                long baseline = process.WorkingSet64, peak = baseline, peakReserved = 0;
                int peakSlots = 0;
                void Sample()
                {
                    process.Refresh();
                    peak = Math.Max(peak, process.WorkingSet64);
                    var usage = harness.Engine.MediaBufferUsage;
                    peakReserved = Math.Max(peakReserved, usage.Bytes);
                    peakSlots = Math.Max(peakSlots, usage.Slots);
                }
                async Task AwaitSampled(Task task)
                {
                    while (!task.IsCompleted)
                    {
                        Sample();
                        await Task.WhenAny(task, Task.Delay(20, ct));
                        ct.ThrowIfCancellationRequested();
                    }
                    await task;
                    Sample();
                }
                var watch = Stopwatch.StartNew();
                AddResult added = harness.Engine.Add(new AddRequest(plan.Tracks[0].Url,
                    FileName: $"{protocol}-long.mp4", Kind: JobKind.Merge, MediaPlanJson: plan.ToJson()));
                Assert.True(added.Ok, added.Message);
                await AwaitSampled(midway.Task.WaitAsync(TimeSpan.FromSeconds(90), ct));
                harness.Engine.Pause(added.JobId);
                Task<JobSnapshot> stopping = harness.WaitForStateAsync(added.JobId, JobState.Paused, seconds: 30);
                await AwaitSampled(stopping);
                JobSnapshot paused = await stopping;
                Assert.True(paused.CommittedBytes > 0);
                Assert.Null(paused.FinalPath);
                Assert.Equal((0, 0L), harness.Engine.MediaBufferUsage);
                Assert.Equal(paused.CommittedBytes, new FileInfo(paused.PartialPath).Length);
                Interlocked.Exchange(ref hold, 0);
                harness.Restart();
                harness.Engine.Resume(added.JobId);
                Task<JobSnapshot> completing = harness.WaitAsync(added.JobId,
                    job => job.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed or JobState.NeedsLink, seconds: 120);
                await AwaitSampled(completing);
                JobSnapshot done = await completing;
                watch.Stop();
                Assert.True(done.State == JobState.Completed, $"{done.State}: {done.Reason} {done.Message}");
                Assert.Equal((0, 0L), harness.Engine.MediaBufferUsage);
                Assert.InRange(peakReserved, 1, 256L * 1024 * 1024);
                Assert.InRange(peakSlots, 1, SegmentBufferLimiter.MaxRetainedSegments);
                using var video = File.OpenRead(assets["video"].Reference);
                using var audio = File.OpenRead(assets["audio"].Reference);
                using var output = File.OpenRead(done.FinalPath!);
                var expected = new[] { Track(video, TrackKind.Video), Track(audio, TrackKind.Audio) };
                MediaMerger.Validate(output, output.Length, expected, default);
                var actual = MediaMerger.Demux(output, output.Length, default);
                Assert.Equal(2, actual.Count);
                AssertSamePayloads(expected[0], video, actual.Single(t => t.Kind == TrackKind.Video), output);
                AssertSamePayloads(expected[1], audio, actual.Single(t => t.Kind == TrackKind.Audio), output);
                foreach (var track in actual) Assert.InRange(track.DurationSeconds, seconds - 1, seconds + 1);
                _output.WriteLine(JsonSerializer.Serialize(new { protocol, seconds, elapsedMs = watch.Elapsed.TotalMilliseconds,
                    committedBeforeRestart = paused.CommittedBytes, outputBytes = output.Length,
                    packets = actual.Sum(t => t.Samples.Count), requests = server.Requests.Values.Sum(queue => queue.Count),
                    peakSlots, peakReservedBytes = peakReserved, peakCombinedWorkingSetDeltaBytes = peak - baseline,
                    verified = true }));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    [Trait("Category", "SegmentedMergeBenchmark")]
    public async Task Measure_local_hls_and_dash_rendition_merges()
    {
        foreach (string protocol in new[] { "hls", "dash" })
        {
            var runs = new List<SegmentedMergeSample>();
            for (int run = 0; run < 4; run++)
            {
                SegmentedMergeSample sample = await RunSegmentedMerge(protocol);
                _output.WriteLine($"segmented: protocol={protocol}; run={run}; elapsed-ms={sample.ElapsedMs:0.###}; media-bytes={sample.MediaBytes}; entity-bytes={sample.EntityBytes}; output-bytes={sample.OutputBytes}; managed-allocated-MiB={sample.AllocatedMiB:0.###}; validation-ms={sample.ValidationMs:0.###}; tracks={sample.TrackCount}; samples={sample.SampleCount}; requests={sample.Requests}");
                if (run > 0) runs.Add(sample);
            }

            _output.WriteLine($"segmented-median: protocol={protocol}; samples=3 after one warm-up; elapsed-ms={Median(runs.Select(run => run.ElapsedMs).ToArray()):0.###}; media-bytes={Median(runs.Select(run => (double)run.MediaBytes).ToArray()):0}; entity-bytes={Median(runs.Select(run => (double)run.EntityBytes).ToArray()):0}; output-bytes={Median(runs.Select(run => (double)run.OutputBytes).ToArray()):0}; managed-allocated-MiB={Median(runs.Select(run => run.AllocatedMiB).ToArray()):0.###}; validation-ms={Median(runs.Select(run => run.ValidationMs).ToArray()):0.###}; requests={Median(runs.Select(run => (double)run.Requests).ToArray()):0}");
        }
    }

    private sealed record SegmentedMergeSample(double ElapsedMs, long MediaBytes, long EntityBytes, long OutputBytes,
        double AllocatedMiB, double ValidationMs, int TrackCount, int SampleCount, int Requests);

    private async Task<SegmentedMergeSample> RunSegmentedMerge(string protocol)
    {
        await using var server = new FaultServer();
        await server.StartAsync();
        MediaMergePlan plan = CreateSegmentedPlan(server, protocol);
        using var harness = new Harness();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var watch = Stopwatch.StartNew();
        AddResult added = harness.Engine.Add(new AddRequest(plan.Tracks[0].Url,
            FileName: $"{protocol}-benchmark.mp4", Kind: JobKind.Merge, MediaPlanJson: plan.ToJson()));
        Assert.True(added.Ok, added.Message);
        JobSnapshot done = await harness.WaitAsync(added.JobId,
            job => job.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed or JobState.NeedsLink);
        watch.Stop();
        string requestedPaths = string.Join(", ", server.Requests.OrderBy(entry => entry.Key)
            .Select(entry => $"{entry.Key}={entry.Value.Count}"));
        Assert.True(done.State == JobState.Completed,
            $"{done.State} {done.Reason}: {done.Message}; requests: {requestedPaths}");

        long allocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        long mediaBytes = ServedMediaBytes(server);
        long entityBytes = ServedEntityBytes(server);
        int requests = server.Requests.Values.Sum(queue => queue.Count);
        long outputBytes = new FileInfo(done.FinalPath!).Length;
        var validationWatch = Stopwatch.StartNew();
        (int trackCount, int sampleCount) = ValidateSegmentedOutput(done.FinalPath!);
        validationWatch.Stop();

        Assert.Equal(protocol == "hls" ? 10 : 8, requests);
        Assert.True(mediaBytes > 0);
        Assert.True(entityBytes >= mediaBytes);
        return new SegmentedMergeSample(watch.Elapsed.TotalMilliseconds, mediaBytes, entityBytes, outputBytes,
            allocatedBytes / (1024.0 * 1024.0), validationWatch.Elapsed.TotalMilliseconds, trackCount, sampleCount, requests);
    }

    private static MediaMergePlan CreateSegmentedPlan(FaultServer server, string protocol)
    {
        const string initName = "av-init.mp4";
        string[] fragmentNames = ["av-1.m4s", "av-2.m4s", "av-3.m4s"];
        byte[] initialization = Fixture(initName);
        var fragments = fragmentNames.Select(Fixture).ToArray();
        var tracks = new List<MergeTrack>(2);

        foreach (string role in new[] { "video", "audio" })
        {
            string root = protocol == "hls" ? $"/hls/segmented-benchmark/{role}" : $"/dash/segmented-benchmark/{role}";
            string url;
            MergeMediaSource source;
            if (protocol == "hls")
            {
                string playlistPath = root + "/index.m3u8";
                string playlist = $"#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n#EXT-X-MAP:URI=\"{initName}\"\n"
                    + string.Concat(fragmentNames.Select(name => $"#EXTINF:1,\n{name}\n")) + "#EXT-X-ENDLIST\n";
                server.HlsPlaylists[playlistPath] = playlist;
                server.HlsFiles[root + "/" + initName] = initialization;
                for (int i = 0; i < fragmentNames.Length; i++)
                    server.HlsFiles[root + "/" + fragmentNames[i]] = fragments[i];
                url = server.Url(playlistPath);
                source = new MergeMediaSource("hls", PlaylistUrl: url);
            }
            else
            {
                string initPath = root + "/" + initName;
                server.Extra[initPath] = initialization;
                var dashPlan = new DashDownloadPlan
                {
                    RepresentationId = role + "-fixture",
                    Initialization = new DashFragment(server.Url(initPath)),
                    Fragments = fragmentNames.Select((name, index) =>
                        new DashFragment(server.Url(root + "/" + name), DurationSeconds: 1, StartSeconds: index)).ToArray(),
                    RequireAudio = role == "audio",
                    RequireVideo = role == "video"
                };
                for (int i = 0; i < fragmentNames.Length; i++)
                    server.Extra[root + "/" + fragmentNames[i]] = fragments[i];
                url = server.Url("/manifest.mpd");
                source = new MergeMediaSource("dash", Dash: dashPlan);
            }

            tracks.Add(new MergeTrack(role, role + "-fixture", url, 0,
                role == "video" ? "mp4" : "m4a", role == "video" ? "h264" : "aac", Source: source));
        }

        return new MediaMergePlan
        {
            Version = 2,
            OutputContainer = "mp4",
            RequireAudio = true,
            RequireVideo = true,
            Tracks = tracks
        };
    }

    private static long ServedMediaBytes(FaultServer server)
    {
        long total = 0;
        foreach (var entry in server.HlsFiles) total = checked(total + (long)entry.Value.Length * server.Hits(entry.Key));
        foreach (var entry in server.Extra) total = checked(total + (long)entry.Value.Length * server.Hits(entry.Key));
        return total;
    }

    private static long ServedEntityBytes(FaultServer server)
    {
        // The fixture server sends complete, uncompressed bodies, so path hit counts give exact entity bytes.
        long total = ServedMediaBytes(server);
        foreach (var entry in server.HlsPlaylists)
            total = checked(total + (long)Encoding.UTF8.GetByteCount(entry.Value) * server.Hits(entry.Key));
        return total;
    }

    private static (int TrackCount, int SampleCount) ValidateSegmentedOutput(string path)
    {
        byte[] sourceBytes = [.. Fixture("av-init.mp4"), .. Fixture("av-1.m4s"), .. Fixture("av-2.m4s"), .. Fixture("av-3.m4s")];
        using var source = new MemoryStream(sourceBytes);
        List<DemuxedTrack> expected = MediaMerger.Demux(source, source.Length, default);
        using var output = File.OpenRead(path);
        MediaMerger.Validate(output, output.Length, expected, default);
        List<DemuxedTrack> actual = MediaMerger.Demux(output, output.Length, default);
        foreach (TrackKind kind in new[] { TrackKind.Video, TrackKind.Audio })
            AssertSamePayloads(expected.Single(track => track.Kind == kind), source,
                actual.Single(track => track.Kind == kind), output);
        return (actual.Count, actual.Sum(track => track.Samples.Count));
    }

    private async Task MeasureRemux(string container, IReadOnlyList<(DemuxedTrack Track, Stream Source)> inputs,
        string outputFolder)
    {
        var mergeTimes = new List<double>();
        var validationTimes = new List<double>();
        var mergeAllocations = new List<double>();
        var validationAllocations = new List<double>();
        var peakGrowth = new List<double>();
        var separateTimes = new List<double>();
        var fusedTimes = new List<double>();
        bool compareDigest = Environment.GetEnvironmentVariable("VESPER_BENCHMARK_FUSED") == "1";
        long outputBytes = 0;
        double outputDuration = 0;
        int packetCount = inputs.Sum(input => input.Track.Samples.Count);

        for (int run = 0; run < 4; run++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var mergeWatch = Stopwatch.StartNew();
            string outputPath = Path.Combine(outputFolder, $"{container}-{run}.media");
            long mergeAllocatedBytes = 0;
            double validationAllocatedMiB = 0;
            double validationMs = 0;
            long peak = await MeasurePeakWorkingSet(() =>
            {
                using var output = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16,
                    FileOptions.None);
                MergeResult result = MediaMerger.Merge(inputs, container, output, default);
                output.Flush(flushToDisk: true);
                outputBytes = result.Bytes;
                outputDuration = result.DurationSeconds;
                mergeWatch.Stop();
                mergeAllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

                long validationAllocatedBytes = GC.GetTotalAllocatedBytes(precise: true);
                var validationWatch = Stopwatch.StartNew();
                MediaMerger.ValidateRemux(output, output.Length, inputs, default);
                validationWatch.Stop();
                validationAllocatedMiB = (GC.GetTotalAllocatedBytes(precise: true) - validationAllocatedBytes) / (1024.0 * 1024.0);
                validationMs = validationWatch.Elapsed.TotalMilliseconds;
                validationAllocations.Add(validationAllocatedMiB);
                validationTimes.Add(validationMs);
                if (compareDigest)
                {
                    // Separate validation just ran; time its full-file digest too.
                    output.Position = 0;
                    var hashWatch = Stopwatch.StartNew();
                    string separate = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(output));
                    separateTimes.Add(validationMs + hashWatch.Elapsed.TotalMilliseconds);
                    var fusedWatch = Stopwatch.StartNew();
                    string fused = MediaMerger.ValidateRemuxAndHash(output, output.Length, inputs, default);
                    fusedTimes.Add(fusedWatch.Elapsed.TotalMilliseconds);
                    Assert.Equal(separate, fused);
                }
            });
            double mergeMs = mergeWatch.Elapsed.TotalMilliseconds;
            double mergeAllocatedMiB = mergeAllocatedBytes / (1024.0 * 1024.0);
            double peakGrowthMiB = peak / (1024.0 * 1024.0);
            double throughputMiBs = outputBytes / (1024.0 * 1024.0) / (mergeMs / 1000.0);
            mergeTimes.Add(mergeMs);
            mergeAllocations.Add(mergeAllocatedMiB);
            peakGrowth.Add(peakGrowthMiB);
            _output.WriteLine(FormattableString.Invariant(
                $"remux-run: container={container}; run={run}; warmup={(run == 0 ? "true" : "false")}; merge-ms={mergeMs:0.###}; validation-ms={validationMs:0.###}; merge-allocated-MiB={mergeAllocatedMiB:0.###}; validation-allocated-MiB={validationAllocatedMiB:0.###}; throughput-MiB-s={throughputMiBs:0.###}; peak-working-set-growth-MiB={peakGrowthMiB:0.###}; packets={packetCount}; output-bytes={outputBytes}"));
            File.Delete(outputPath);
        }

        if (compareDigest)
            _output.WriteLine($"digest-comparison: container={container}; separate-ms={Median(separateTimes.Skip(1).ToArray()):0.###}; fused-ms={Median(fusedTimes.Skip(1).ToArray()):0.###}");
        double medianMerge = Median(mergeTimes.Skip(1).ToArray());
        double medianValidation = Median(validationTimes.Skip(1).ToArray());
        double medianMergeAllocated = Median(mergeAllocations.Skip(1).ToArray());
        double medianValidationAllocated = Median(validationAllocations.Skip(1).ToArray());
        double peakWorkingSetGrowthMiB = peakGrowth.Max();
        double mibPerSecond = outputBytes / (1024.0 * 1024.0) / (medianMerge / 1000.0);
        _output.WriteLine($"remux: container={container}; duration={outputDuration:0.###}s; samples={inputs.Sum(input => input.Track.Samples.Count)}; bytes={outputBytes}; merge-p50-ms={medianMerge:0.###}; validate-p50-ms={medianValidation:0.###}; merge-MiB-s={mibPerSecond:0.###}; merge-allocated-MiB={medianMergeAllocated:0.###}; validate-allocated-MiB={medianValidationAllocated:0.###}; peak-process-working-set-growth-MiB={peakWorkingSetGrowthMiB:0.###}");
    }

    private static async Task<long> MeasurePeakWorkingSet(Action operation)
    {
        using var done = new ManualResetEventSlim();
        using Process initial = Process.GetCurrentProcess();
        initial.Refresh();
        long baseline = initial.WorkingSet64;
        long peak = baseline;
        Task sampler = Task.Run(() =>
        {
            using Process process = Process.GetCurrentProcess();
            while (!done.Wait(10))
            {
                process.Refresh();
                long current = process.WorkingSet64;
                long observed;
                do
                {
                    observed = Interlocked.Read(ref peak);
                    if (current <= observed) break;
                }
                while (Interlocked.CompareExchange(ref peak, current, observed) != observed);
            }
            process.Refresh();
            long final = process.WorkingSet64;
            if (final > Interlocked.Read(ref peak)) Interlocked.Exchange(ref peak, final);
        });

        try
        {
            operation();
        }
        finally
        {
            done.Set();
            await sampler;
        }
        return Math.Max(0, peak - baseline);
    }

    private static double Median(double[] values)
    {
        Array.Sort(values);
        return values[values.Length / 2];
    }

    private static DemuxedTrack Track(Stream s, TrackKind kind) => MediaMerger.Demux(s, s.Length, default).First(t => t.Kind == kind);

    private static (MemoryStream Output, string Container) Merge(byte[] video, byte[] audio, string? requested = null)
    {
        var vs = new MemoryStream(video);
        var aus = new MemoryStream(audio);
        DemuxedTrack v = Track(vs, TrackKind.Video), a = Track(aus, TrackKind.Audio);
        string container = MediaMerger.ChooseContainer([v, a], requested) ?? throw new InvalidOperationException("no legal container");
        var output = new MemoryStream();
        MediaMerger.Merge([(v, vs), (a, aus)], container, output, default);
        MediaMerger.Validate(output, output.Length, [v, a], default);
        var merged = MediaMerger.Demux(output, output.Length, default);
        AssertSamePayloads(v, vs, merged[0], output);
        AssertSamePayloads(a, aus, merged[1], output);
        return (output, container);
    }

    private static void AssertSamePayloads(DemuxedTrack source, Stream sourceStream, DemuxedTrack merged, Stream mergedStream)
    {
        Assert.Equal(source.Samples.Count, merged.Samples.Count);
        for (int i = 0; i < source.Samples.Count; i++)
        {
            var a = new byte[source.Samples[i].Size];
            var b = new byte[merged.Samples[i].Size];
            MuxIo.ReadExact(sourceStream, source.Samples[i].Offset, a);
            MuxIo.ReadExact(mergedStream, merged.Samples[i].Offset, b);
            Assert.True(a.AsSpan().SequenceEqual(b), $"{source.Kind} sample {i} differs after remux");
            Assert.Equal(source.Samples[i].Key, merged.Samples[i].Key);
            Assert.Equal(source.Samples[i].DiscardPaddingNs, merged.Samples[i].DiscardPaddingNs);
        }
    }

    [Fact]
    public void RealH264AndAac_RemuxToFastStartMp4_WithEverySampleIntact()
    {
        var (output, container) = Merge(Fixture("video-only.mp4"), AacFmp4());
        Assert.Equal("mp4", container);
        byte[] bytes = output.ToArray();
        Assert.Equal("ftyp", Encoding.ASCII.GetString(bytes, 4, 4));
        int moov = bytes.AsSpan().IndexOf("moov"u8), mdat = bytes.AsSpan().IndexOf("mdat"u8);
        Assert.True(moov > 0 && moov < mdat, "moov must precede mdat (progressive playback)");
        Assert.Equal(-1, bytes.AsSpan().IndexOf("moof"u8));                 // flat output, not concatenated fragments
    }

    [Fact]
    public void RealVp9AndOpus_RemuxToWebm()
    {
        var (output, container) = Merge(Fixture("video-only.webm"), Fixture("muxed.webm"));
        Assert.Equal("webm", container);
        Assert.True(output.ToArray().AsSpan().IndexOf("webm"u8) is > 0 and < 64);
        Assert.Equal(13_500_000, Track(output, TrackKind.Audio).Samples[^1].DiscardPaddingNs);
    }

    [Fact]
    public void MatroskaMerge_RetainsTitleTagsAndChapters()
    {
        var videoStream = new MemoryStream(Fixture("video-only.mp4"));
        var audioStream = new MemoryStream(Fixture("muxed.webm"));
        DemuxedTrack video = Track(videoStream, TrackKind.Video), audio = Track(audioStream, TrackKind.Audio);
        double duration = Math.Min(video.DurationSeconds, audio.DurationSeconds);
        Assert.True(duration > 0.1, $"fixture duration was {duration:0.###} seconds");
        TimeSpan mediaDuration = TimeSpan.FromSeconds(duration);
        TimeSpan end = TimeSpan.FromSeconds(duration * 0.8);
        TimeSpan middle = TimeSpan.FromTicks(end.Ticks / 2);
        var metadata = new MediaMergeMetadata
        {
            Title = "A short film",
            Uploader = "VESPER test channel",
            Description = "A native chapter metadata check.",
            Artist = "Fixture Artist",
            Album = "Fixture Album",
            AlbumArtist = "Fixture Album Artist",
            TrackNumber = 2,
            DiscNumber = 1,
            ReleaseDate = "2024-03-12",
            Duration = mediaDuration,
            Chapters =
            [
                new MediaMergeChapter("Opening", TimeSpan.Zero, middle),
                new MediaMergeChapter("Ending", middle, end)
            ]
        };
        var output = new MemoryStream();

        MergeResult result = MediaMerger.Merge([(video, videoStream), (audio, audioStream)], "mkv", output, default, metadata);
        MediaMerger.Validate(output, output.Length, [video, audio], default, metadata);
        MediaMergeMetadata stored = WebmDemuxer.ReadMetadata(output, output.Length);

        Assert.Equal("mkv", result.Container);
        Assert.Equal(metadata.Title, stored.Title);
        Assert.Equal(metadata.Uploader, stored.Uploader);
        Assert.Equal(metadata.Description, stored.Description);
        Assert.Equal(metadata.Artist, stored.Artist);
        Assert.Equal(metadata.Album, stored.Album);
        Assert.Equal(metadata.AlbumArtist, stored.AlbumArtist);
        Assert.Equal(metadata.TrackNumber, stored.TrackNumber);
        Assert.Equal(metadata.DiscNumber, stored.DiscNumber);
        Assert.Equal(metadata.ReleaseDate, stored.ReleaseDate);
        Assert.Equal(metadata.Chapters, stored.Chapters);
    }

    [Fact]
    public void ThumbnailValidation_RequiresBoundedWellFormedImage()
    {
        byte[] png = TinyPng();
        MediaThumbnail thumbnail = Assert.IsType<MediaThumbnail>(MediaThumbnail.TryCreate(png));

        Assert.Equal("image/png", thumbnail.MediaType);
        Assert.Equal("cover.png", thumbnail.FileName);
        Assert.Equal(Payloads.Sha256(png), thumbnail.Sha256);
        Assert.Null(MediaThumbnail.TryCreate(png[..^1]));
        Assert.Null(MediaThumbnail.TryCreate(Payloads.Make(MediaThumbnail.MaxBytes + 1, 12)));
    }

    [Fact]
    public void Mp4Merge_Retains3GppMetadataAndChapterMarkers()
    {
        var videoStream = new MemoryStream(Fixture("video-only.mp4"));
        var audioStream = new MemoryStream(AacFmp4());
        DemuxedTrack video = Track(videoStream, TrackKind.Video), audio = Track(audioStream, TrackKind.Audio);
        double duration = Math.Min(video.DurationSeconds, audio.DurationSeconds);
        var metadata = new MediaMergeMetadata
        {
            Title = "MP4 chapter sample",
            Uploader = "VESPER uploader",
            Description = "Stored as 3GPP metadata.",
            Duration = TimeSpan.FromSeconds(duration),
            Chapters =
            [
                new MediaMergeChapter("Opening", TimeSpan.Zero),
                new MediaMergeChapter("Next", TimeSpan.FromSeconds(duration / 2))
            ]
        };
        var output = new MemoryStream();

        MergeResult result = MediaMerger.Merge([(video, videoStream), (audio, audioStream)], "mp4", output, default, metadata);
        MediaMerger.Validate(output, output.Length, [video, audio], default, result.Metadata);
        MediaMergeMetadata stored = Mp4Demuxer.ReadMetadata(output, output.Length);

        Assert.Equal("MP4 chapter sample", stored.Title);
        Assert.Equal("VESPER uploader", stored.Uploader);
        Assert.Equal("Stored as 3GPP metadata.", stored.Description);
        Assert.Equal(result.Metadata!.Chapters, stored.Chapters);
        Assert.Equal(2, MediaMerger.Demux(output, output.Length, default).Count);
    }

    [Fact]
    public void M4aMerge_EmbedsMusicTagsAndValidatedCoverWithoutChangingAudioSamples()
    {
        var audioStream = new MemoryStream(AacFmp4());
        DemuxedTrack audio = Track(audioStream, TrackKind.Audio);
        var metadata = new MediaMergeMetadata
        {
            Title = "Song One",
            Artist = "Fixture Band",
            Album = "Fixture Album",
            AlbumArtist = "Fixture Band",
            TrackNumber = 2,
            DiscNumber = 1,
            ReleaseDate = "2024-03-12"
        };
        MediaThumbnail thumbnail = Assert.IsType<MediaThumbnail>(MediaThumbnail.TryCreate(TinyPng()));
        var output = new MemoryStream();

        MergeResult result = MediaMerger.Merge([(audio, audioStream)], "m4a", output, default, metadata, thumbnail);
        MediaMerger.Validate(output, output.Length, [audio], default, result.Metadata, result.ThumbnailSha256);
        MediaMergeMetadata stored = Mp4Demuxer.ReadMetadata(output, output.Length);
        MediaThumbnail storedCover = Assert.IsType<MediaThumbnail>(Mp4Demuxer.ReadThumbnail(output, output.Length));
        DemuxedTrack muxedAudio = Assert.Single(MediaMerger.Demux(output, output.Length, default));

        Assert.Equal(metadata.Title, stored.Title);
        Assert.Equal(metadata.Artist, stored.Artist);
        Assert.Equal(metadata.Album, stored.Album);
        Assert.Equal(metadata.AlbumArtist, stored.AlbumArtist);
        Assert.Equal(metadata.TrackNumber, stored.TrackNumber);
        Assert.Equal(metadata.DiscNumber, stored.DiscNumber);
        Assert.Equal(metadata.ReleaseDate, stored.ReleaseDate);
        Assert.Equal(thumbnail.Sha256, storedCover.Sha256);
        AssertSamePayloads(audio, audioStream, muxedAudio, output);
        Assert.True(output.ToArray().AsSpan().IndexOf(new byte[] { 0xA9, (byte)'n', (byte)'a', (byte)'m' }) >= 0);

        string? qaPath = Environment.GetEnvironmentVariable("VESPER_MEDIA_QA");
        if (!string.IsNullOrWhiteSpace(qaPath))
        {
            string fullPath = Path.GetFullPath(qaPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            using var qaFile = File.Create(fullPath);
            output.Position = 0;
            output.CopyTo(qaFile);
        }
    }

    [Fact]
    public void WebmAudioMergeEmbedsMusicTagsAndCoverWithoutChangingAudioSamples()
    {
        var source = new MemoryStream(Fixture("quiet-track.webm"));
        DemuxedTrack audio = Assert.Single(MediaMerger.Demux(source, source.Length, default), track => track.Kind == TrackKind.Audio);
        var metadata = new MediaMergeMetadata
        {
            Title = "Song One", Artist = "Fixture Band", Album = "Fixture Album", AlbumArtist = "Fixture Band",
            TrackNumber = 2, DiscNumber = 1, ReleaseDate = "2024-03-12"
        };
        MediaThumbnail thumbnail = Assert.IsType<MediaThumbnail>(MediaThumbnail.TryCreate(TinyPng()));
        var output = new MemoryStream();

        MergeResult result = MediaMerger.Merge([(audio, source)], "webm", output, default, metadata, thumbnail);
        MediaMerger.Validate(output, output.Length, [audio], default, result.Metadata, result.ThumbnailSha256);
        MediaMergeMetadata stored = WebmDemuxer.ReadMetadata(output, output.Length);
        MediaThumbnail storedCover = Assert.IsType<MediaThumbnail>(WebmDemuxer.ReadThumbnail(output, output.Length));
        DemuxedTrack muxedAudio = Assert.Single(MediaMerger.Demux(output, output.Length, default));

        Assert.Equal("webm", result.Container);
        Assert.Equal(metadata.Title, stored.Title);
        Assert.Equal(metadata.Artist, stored.Artist);
        Assert.Equal(metadata.Album, stored.Album);
        Assert.Equal(metadata.AlbumArtist, stored.AlbumArtist);
        Assert.Equal(metadata.TrackNumber, stored.TrackNumber);
        Assert.Equal(metadata.DiscNumber, stored.DiscNumber);
        Assert.Equal(metadata.ReleaseDate, stored.ReleaseDate);
        Assert.Equal(thumbnail.Sha256, storedCover.Sha256);
        AssertSamePayloads(audio, source, muxedAudio, output);

        string? qaPath = Environment.GetEnvironmentVariable("VESPER_MEDIA_QA_WEBM_MUSIC");
        if (!string.IsNullOrWhiteSpace(qaPath))
        {
            string fullPath = Path.GetFullPath(qaPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            using var qaFile = File.Create(fullPath);
            output.Position = 0;
            output.CopyTo(qaFile);
        }
    }

    [Fact]
    public async Task WebmAudioMergeJobPublishesMetadataAndCoverWithoutChangingAudioSamples()
    {
        await using var server = new FaultServer();
        byte[] sourceBytes = Fixture("quiet-track.webm");
        server.Extra["/m/audio.webm"] = sourceBytes;
        server.Extra["/m/cover.png"] = TinyPng();
        await server.StartAsync();
        using var harness = new Harness();
        using var source = new MemoryStream(sourceBytes);
        DemuxedTrack audio = Assert.Single(MediaMerger.Demux(source, source.Length, default), track => track.Kind == TrackKind.Audio);
        var plan = new MediaMergePlan
        {
            Provider = "test", MediaId = "webm-song", OutputContainer = "webm",
            Tracks = [new MergeTrack("audio", "opus-track", server.Url("/m/audio.webm"), sourceBytes.Length, "webm", "opus", "audio-id")]
        };
        var metadata = new MediaMergeMetadata
        {
            Title = "Song One", Artist = "Fixture Band", Album = "Fixture Album", AlbumArtist = "Fixture Band",
            TrackNumber = 2, DiscNumber = 1, ReleaseDate = "2024-03-12"
        };
        plan = plan with { Metadata = metadata };
        AddResult added = harness.Engine.Add(new AddRequest(server.Url("/m/audio.webm"), FileName: "song.webm",
            Kind: JobKind.Merge, MediaProvider: "test", MediaId: "webm-song", MediaPlanJson: plan.ToJson(),
            MediaThumbnailUrl: server.Url("/m/cover.png")));
        Assert.True(added.Ok, added.Message);
        JobSnapshot? done = await harness.WaitAsync(added.JobId,
            job => job.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);

        Assert.Equal(JobState.Completed, done!.State);
        using var output = File.OpenRead(done.FinalPath!);
        MediaMergeMetadata stored = WebmDemuxer.ReadMetadata(output, output.Length);
        MediaThumbnail storedCover = Assert.IsType<MediaThumbnail>(WebmDemuxer.ReadThumbnail(output, output.Length));
        DemuxedTrack muxedAudio = Assert.Single(MediaMerger.Demux(output, output.Length, default));

        Assert.Equal("Song One", stored.Title);
        Assert.Equal("Fixture Band", stored.Artist);
        Assert.Equal("Fixture Album", stored.Album);
        Assert.Equal("Fixture Band", stored.AlbumArtist);
        Assert.Equal(2, stored.TrackNumber);
        Assert.Equal(1, stored.DiscNumber);
        Assert.Equal("2024-03-12", stored.ReleaseDate);
        Assert.Equal(Payloads.Sha256(TinyPng()), storedCover.Sha256);
        AssertSamePayloads(audio, source, muxedAudio, output);
        Assert.Single(harness.Files());

        string? qaPath = Environment.GetEnvironmentVariable("VESPER_MEDIA_QA_WEBM_ENGINE");
        if (!string.IsNullOrWhiteSpace(qaPath))
        {
            string fullPath = Path.GetFullPath(qaPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            using var qaFile = File.Create(fullPath);
            output.Position = 0;
            output.CopyTo(qaFile);
        }
    }

    [Fact]
    public void M4aMerge_InvalidOrMissingCoverDoesNotPreventAudioOutput()
    {
        var audioStream = new MemoryStream(AacFmp4());
        DemuxedTrack audio = Track(audioStream, TrackKind.Audio);
        var output = new MemoryStream();

        Assert.Null(MediaThumbnail.TryCreate([1, 2, 3, 4]));
        var metadata = new MediaMergeMetadata { Title = "Song One" };
        MediaMerger.Merge([(audio, audioStream)], "m4a", output, default, metadata, thumbnail: null);
        MediaMerger.Validate(output, output.Length, [audio], default, metadata);
        Assert.Null(Mp4Demuxer.ReadThumbnail(output, output.Length));
    }

    [Fact]
    public void H264WithOpus_GoesToMatroska_NeverMislabelledAsMp4OrWebm()
    {
        var vs = new MemoryStream(Fixture("video-only.mp4"));
        var aus = new MemoryStream(Fixture("muxed.webm"));
        DemuxedTrack v = Track(vs, TrackKind.Video), a = Track(aus, TrackKind.Audio);
        Assert.Null(MediaMerger.ChooseContainer([v, a], "mp4"));
        Assert.Null(MediaMerger.ChooseContainer([v, a], "webm"));
        var (_, container) = Merge(Fixture("video-only.mp4"), Fixture("muxed.webm"));
        Assert.Equal("mkv", container);
    }

    [Fact]
    public void Vp9WithAac_RequestedAsMp4_IsRefused()
    {
        var vs = new MemoryStream(Fixture("video-only.webm"));
        var aus = new MemoryStream(AacFmp4());
        Assert.Null(MediaMerger.ChooseContainer([Track(vs, TrackKind.Video), Track(aus, TrackKind.Audio)], "mp4"));
        Assert.Equal("mkv", MediaMerger.ChooseContainer([Track(vs, TrackKind.Video), Track(aus, TrackKind.Audio)], null));
    }

    [Fact]
    public void AudioOnlyFragmentedM4a_IsNormalisedToFlatM4a()
    {
        var aus = new MemoryStream(AacFmp4());
        var a = Track(aus, TrackKind.Audio);
        Assert.Equal("m4a", MediaMerger.ChooseContainer([a], "m4a"));
        var output = new MemoryStream();
        MediaMerger.Merge([(a, aus)], "m4a", output, default);
        MediaMerger.Validate(output, output.Length, [a], default);
    }

    [Fact]
    public void TruncatedOrCorruptInputs_AreRejected()
    {
        byte[] aac = AacFmp4();
        Assert.Throws<MediaContainerException>(() => { var s = new MemoryStream(aac[..^200]); MediaMerger.Demux(s, s.Length, default); });
        byte[] badSize = (byte[])aac.Clone();
        badSize[0] = 0x7F;                                                   // first box claims ~2 GB
        Assert.Throws<MediaContainerException>(() => { var s = new MemoryStream(badSize); MediaMerger.Demux(s, s.Length, default); });
        var random = new byte[4096];
        new Random(7).NextBytes(random);
        Assert.Throws<MediaContainerException>(() => { var s = new MemoryStream(random); MediaMerger.Demux(s, s.Length, default); });
        byte[] webm = Fixture("video-only.webm");
        Assert.Throws<MediaContainerException>(() => { var s = new MemoryStream(webm[..(webm.Length / 2)]); MediaMerger.Demux(s, s.Length, default); });
    }

    [Fact]
    public void EncryptedSampleEntries_AreRejectedAsDrm()
    {
        byte[] video = Fixture("video-only.mp4");
        byte[] encrypted = Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(video).Replace("avc1", "encv"));
        var ex = Assert.Throws<MediaContainerException>(() => { var s = new MemoryStream(encrypted); MediaMerger.Demux(s, s.Length, default); });
        Assert.Contains("DRM", ex.Message);
        byte[] webm = Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(Fixture("video-only.webm")).Replace("V_VP9", "V_XX9"));
        Assert.Throws<MediaContainerException>(() => { var s = new MemoryStream(webm); MediaMerger.Demux(s, s.Length, default); });
    }

    private static MediaMergePlan Plan(string baseUrl, long videoSize = 100, long audioSize = 50, string? identity = "id") => new()
    {
        Provider = "test", MediaId = "m1", OutputContainer = "mp4", RequireVideo = true,
        Tracks =
        [
            new MergeTrack("video", "v1", baseUrl + "/v?sig=1", videoSize, "mp4", "h264", identity is null ? null : identity + "-v"),
            new MergeTrack("audio", "a1", baseUrl + "/a?sig=1", audioSize, "m4a", "aac", identity is null ? null : identity + "-a")
        ]
    };

    [Fact]
    public void MergePlan_ContinuationRequiresByteIdentity_NotUrls()
    {
        var original = Plan("https://cdn.example.com");
        var refreshed = original with { Tracks = original.Tracks.Select(t => t with { Url = t.Url.Replace("sig=1", "sig=2") }).ToArray() };
        Assert.True(original.CanContinueWith(refreshed, out _));
        Assert.True(original.CanContinueWith(original with
        {
            Metadata = new MediaMergeMetadata { Title = "Updated title" }
        }, out _));
        Assert.False(original.CanContinueWith(Plan("https://cdn.example.com", videoSize: 101), out _));
        Assert.False(Plan("https://cdn.example.com", identity: null).CanContinueWith(Plan("https://cdn.example.com", identity: null), out _));
        Assert.True(MediaMergePlan.TryParse(original.ToJson(), allowPrivate: false, out _, out _));
        Assert.False(MediaMergePlan.TryParse(Plan("http://127.0.0.1:9").ToJson(), allowPrivate: false, out _, out _));
        Assert.False(MediaMergePlan.TryParse((original with { OutputContainer = "m4a" }).ToJson(), false, out _, out _));
        Assert.False(MediaMergePlan.TryParse((original with
        {
            Metadata = new MediaMergeMetadata
            {
                Chapters = [new MediaMergeChapter("Bad chapter", TimeSpan.FromSeconds(-1))]
            }
        }).ToJson(), false, out _, out _));
        Assert.False(MediaMergePlan.TryParse((original with
        {
            Metadata = new MediaMergeMetadata { TrackNumber = 0, ReleaseDate = "next spring" }
        }).ToJson(), false, out _, out _));
        Assert.False(MediaMergePlan.TryParse((original with { Tracks = [.. original.Tracks, .. original.Tracks, .. original.Tracks] }).ToJson(), false, out _, out _));
    }

    [Fact]
    public void MediaTransferBridge_PreparesSeparateHlsRenditionsAsOneNativeMerge()
    {
        var video = new MediaRepresentation
        {
            Id = "hls-video-720", Url = new Uri("https://cdn.example.com/video.m3u8"), Protocol = StreamProtocol.Hls,
            Content = StreamContent.VideoOnly, Container = "mp4", VideoCodec = "h264", Height = 720
        };
        var audio = new MediaRepresentation
        {
            Id = "hls-audio-main", Url = new Uri("https://cdn.example.com/audio.m3u8"), Protocol = StreamProtocol.Hls,
            Content = StreamContent.AudioOnly, Container = "m4a", AudioCodec = "aac", IsDefaultAudio = true,
            AudioTrackId = "main", AudioLanguage = "en"
        };
        var commentary = audio with { Id = "hls-audio-commentary", AudioTrackId = "commentary", IsDefaultAudio = false };
        var item = new MediaItem
        {
            SourceUrl = new Uri("https://video.example.com/watch/one"), Provider = "hls", MediaId = "one", Title = "One",
            Description = "A test description.", Uploader = "Test channel", Duration = TimeSpan.FromSeconds(6),
            Artist = "Known artist", Album = "Known album", AlbumArtist = "Album artist",
            TrackNumber = 2, DiscNumber = 1, ReleaseDate = "2024-03-12",
            Chapters = [new Chapter("Start", TimeSpan.Zero, TimeSpan.FromSeconds(3)),
                new Chapter("Finish", TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6))],
            Representations = [video, audio, commentary],
            AudioTracks = [new AudioTrack("main", "en", "Main", true), new AudioTrack("commentary", "en", "Commentary")]
        };

        var prepared = MediaTransferBridge.Prepare(item, FormatPreferences.BestQuality);

        Assert.Null(prepared.Error);
        Assert.NotNull(prepared.Choice);
        Assert.Equal(JobKind.Merge, prepared.Choice!.Kind);
        Assert.Equal(".mp4", Path.GetExtension(prepared.Choice.FileName));
        Assert.True(MediaMergePlan.TryParse(prepared.Choice.MediaPlanJson, allowPrivate: false, out MediaMergePlan plan, out string error), error);
        Assert.Equal(2, plan.Version);
        Assert.Collection(plan.Tracks,
            track => Assert.Equal("hls", track.Source?.Protocol),
            track => Assert.Equal("hls", track.Source?.Protocol));
        Assert.Equal("One", plan.Metadata?.Title);
        Assert.Equal("Test channel", plan.Metadata?.Uploader);
        Assert.Equal("A test description.", plan.Metadata?.Description);
        Assert.Equal("Known artist", plan.Metadata?.Artist);
        Assert.Equal("Known album", plan.Metadata?.Album);
        Assert.Equal("Album artist", plan.Metadata?.AlbumArtist);
        Assert.Equal(2, plan.Metadata?.TrackNumber);
        Assert.Equal(1, plan.Metadata?.DiscNumber);
        Assert.Equal("2024-03-12", plan.Metadata?.ReleaseDate);
        Assert.Equal(2, plan.Metadata?.Chapters.Count);

        var selectedTrack = MediaTransferBridge.Prepare(item,
            FormatPreferences.BestQuality with { AudioTrackId = "commentary" });
        Assert.Null(selectedTrack.Error);
        Assert.True(MediaMergePlan.TryParse(selectedTrack.Choice?.MediaPlanJson, false, out MediaMergePlan selectedPlan, out error), error);
        Assert.Equal("hls-audio-commentary", selectedPlan.Tracks.Single(track => track.Role == "audio").FormatId);

        var clipped = MediaTransferBridge.Prepare(item, FormatPreferences.BestQuality,
            clipStartSeconds: 1.1, clipEndSeconds: 2.2);
        Assert.Null(clipped.Error);
        Assert.True(MediaMergePlan.TryParse(clipped.Choice?.MediaPlanJson, false, out MediaMergePlan clippedPlan, out error), error);
        Assert.Equal(new MediaTimeRange(1.1, 2.2), clippedPlan.ClipRange);
        Assert.Empty(clippedPlan.Metadata!.Chapters);
        Assert.True(MediaTransferBridge.SupportsTimeRange(clipped.Choice!));
    }

    [Fact]
    public void MediaTransferBridge_QueuesDirectSubtitlesAsSeparateHttpFiles()
    {
        var stream = new MediaRepresentation
        {
            Id = "muxed", Url = new Uri("https://cdn.example.com/video.mp4"),
            Content = StreamContent.VideoAndAudio, Container = "mp4", VideoCodec = "h264", AudioCodec = "aac"
        };
        var subtitle = new SubtitleTrack(new Uri("https://cdn.example.com/captions/en.vtt"), "en", "English", "vtt");
        var french = new SubtitleTrack(new Uri("https://cdn.example.com/captions/fr.srt"), "fr", "French", "srt");
        var item = new MediaItem
        {
            SourceUrl = new Uri("https://video.example.com/watch/one"), Provider = "test", MediaId = "one",
            Title = "One", Representations = [stream], Subtitles = [subtitle, french]
        };
        var defaults = MediaTransferBridge.Prepare(item, FormatPreferences.BestQuality);
        Assert.Null(defaults.Error);
        Assert.Empty(defaults.Choice!.SubtitleTracks ?? []);
        FormatPreferences preferences = FormatPreferences.BestQuality with { SubtitleLanguages = ["en", "fr"] };

        var prepared = MediaTransferBridge.Prepare(item, preferences);
        var exact = MediaTransferBridge.Prepare(item, preferences, stream);
        Assert.Null(prepared.Error);
        Assert.Null(exact.Error);
        MediaDownloadChoice[] jobs = [.. MediaTransferBridge.ExpandSubtitleChoices([prepared.Choice!])];

        Assert.Equal(2, exact.Choice!.SubtitleTracks!.Count);
        Assert.Equal(3, jobs.Length);
        Assert.Equal(JobKind.Http, jobs[1].Kind);
        Assert.Equal(subtitle.Url.AbsoluteUri, jobs[1].Url);
        Assert.Equal("One.en.vtt", jobs[1].FileName);
        Assert.Equal("Subtitle · en", jobs[1].Quality);
        Assert.Null(jobs[1].Provider);
        Assert.Null(jobs[1].MediaPlanJson);
        Assert.Null(jobs[1].SubtitleTracks);
        Assert.Equal(JobKind.Http, jobs[2].Kind);
        Assert.Equal(french.Url.AbsoluteUri, jobs[2].Url);
        Assert.Equal("One.fr.srt", jobs[2].FileName);
        Assert.Null(jobs[2].SubtitleTracks);

        var segmented = MediaTransferBridge.Prepare(item with
        {
            Subtitles = [subtitle with { Format = "hls-webvtt" }]
        }, preferences);
        Assert.Null(segmented.Error);
        MediaDownloadChoice segmentedJob = Assert.Single(MediaTransferBridge.ExpandSubtitleChoices([segmented.Choice!]).Skip(1));
        Assert.Equal(JobKind.Hls, segmentedJob.Kind);
        Assert.Equal("One.en.srt", segmentedJob.FileName);
        Assert.True(HlsWebVttPlan.TryParse(segmentedJob.MediaPlanJson, out HlsWebVttPlan subtitlePlan));
        Assert.Equal("srt", subtitlePlan.OutputFormat);

        var unsupported = MediaTransferBridge.Prepare(item with
        {
            Subtitles = [subtitle with { Format = "imsc1" }]
        }, preferences);
        Assert.Null(unsupported.Error);
        Assert.Equal(JobKind.Http, unsupported.Choice!.Kind);
        Assert.Contains("weren't available", unsupported.Choice.SubtitleNotice, StringComparison.OrdinalIgnoreCase);
        Assert.Single(MediaTransferBridge.ExpandSubtitleChoices([unsupported.Choice]));
    }

    [Fact]
    public void MediaTransferBridge_EmbedsOnlyOnOptInAndKeepsSelectedSubtitleSidecars()
    {
        var stream = new MediaRepresentation
        {
            Id = "muxed", Url = new Uri("https://cdn.example.com/video.mp4"),
            Content = StreamContent.VideoAndAudio, Container = "mp4", VideoCodec = "h264", AudioCodec = "aac",
            FileSize = 8_000_000, ContentIdentity = "video-etag-and-size"
        };
        var english = new SubtitleTrack(new Uri("https://cdn.example.com/captions/en.srt"), "en", "English", "srt");
        var french = new SubtitleTrack(new Uri("https://cdn.example.com/captions/fr.vtt"), "fr", "French", "vtt");
        var item = new MediaItem
        {
            SourceUrl = new Uri("https://video.example.com/watch/one"), Provider = "test", MediaId = "one",
            Title = "One", Representations = [stream], Subtitles = [english, french]
        };
        FormatPreferences preferences = FormatPreferences.BestQuality with { SubtitleLanguages = ["en", "fr"] };

        var defaultChoice = MediaTransferBridge.Prepare(item, preferences);
        Assert.Null(defaultChoice.Error);
        Assert.Equal(JobKind.Http, defaultChoice.Choice!.Kind);
        Assert.False(MediaMergePlan.TryParse(defaultChoice.Choice.MediaPlanJson, false, out _, out _));

        var optedIn = MediaTransferBridge.Prepare(item, preferences with { EmbedSubtitles = true });
        Assert.Null(optedIn.Error);
        Assert.Equal(JobKind.Merge, optedIn.Choice!.Kind);
        Assert.Equal(2, optedIn.Choice.EmbeddedSubtitleCount);
        Assert.True(MediaMergePlan.TryParse(optedIn.Choice.MediaPlanJson, false, out MediaMergePlan plan, out string error), error);
        Assert.Equal("mp4", plan.OutputContainer);
        Assert.Equal("muxed", Assert.Single(plan.Tracks).Role);
        Assert.Collection(plan.Subtitles,
            subtitle => { Assert.Equal(english.Url.AbsoluteUri, subtitle.Url); Assert.Equal("en", subtitle.Language); Assert.Equal("English", subtitle.Name); },
            subtitle => { Assert.Equal(french.Url.AbsoluteUri, subtitle.Url); Assert.Equal("fr", subtitle.Language); Assert.Equal("French", subtitle.Name); });

        MediaDownloadChoice[] jobs = [.. MediaTransferBridge.ExpandSubtitleChoices([optedIn.Choice])];
        Assert.Equal(3, jobs.Length);
        Assert.Equal(JobKind.Merge, jobs[0].Kind);
        Assert.Equal(2, jobs[0].EmbeddedSubtitleCount);
        Assert.Equal(JobKind.Http, jobs[1].Kind);
        Assert.Equal(english.Url.AbsoluteUri, jobs[1].Url);
        Assert.Equal(0, jobs[1].EmbeddedSubtitleCount);
        Assert.Null(jobs[1].SubtitleNotice);
        Assert.Equal(JobKind.Http, jobs[2].Kind);
        Assert.Equal(french.Url.AbsoluteUri, jobs[2].Url);
    }

    [Fact]
    public void MediaTransferBridge_LeavesEverySidecarWhenTheEmbeddingTrackLimitIsExceeded()
    {
        var stream = new MediaRepresentation
        {
            Id = "muxed", Url = new Uri("https://cdn.example.com/video.mp4"),
            Content = StreamContent.VideoAndAudio, Container = "mp4", VideoCodec = "h264", AudioCodec = "aac",
            FileSize = 8_000_000, ContentIdentity = "video-etag-and-size"
        };
        SubtitleTrack[] subtitles = Enumerable.Range(0, 26).Select(index =>
        {
            string language = ((char)('a' + index)).ToString() + "a";
            return new SubtitleTrack(new Uri($"https://cdn.example.com/captions/{language}.srt"), language, language, "srt");
        }).ToArray();
        var item = new MediaItem
        {
            SourceUrl = new Uri("https://video.example.com/watch/one"), Provider = "test", MediaId = "one",
            Title = "One", Representations = [stream], Subtitles = subtitles
        };
        FormatPreferences preferences = FormatPreferences.BestQuality with
        {
            SubtitleLanguages = subtitles.Select(subtitle => subtitle.Language).ToArray(),
            EmbedSubtitles = true
        };

        var prepared = MediaTransferBridge.Prepare(item, preferences);

        Assert.Null(prepared.Error);
        Assert.Equal(JobKind.Merge, prepared.Choice!.Kind);
        Assert.Equal(0, prepared.Choice.EmbeddedSubtitleCount);
        Assert.Contains("too many subtitles", prepared.Choice.SubtitleNotice, StringComparison.OrdinalIgnoreCase);
        Assert.True(MediaMergePlan.TryParse(prepared.Choice.MediaPlanJson, false, out MediaMergePlan plan, out string error), error);
        Assert.Empty(plan.Subtitles);
        MediaDownloadChoice[] jobs = [.. MediaTransferBridge.ExpandSubtitleChoices([prepared.Choice])];
        Assert.Equal(27, jobs.Length);
        Assert.Equal(subtitles.Length, jobs.Skip(1).Count());
    }

    [Fact]
    public void SubtitlePickersFilterUnsupportedTracksAndMediaStillQueuesSupportedSidecars()
    {
        var stream = new MediaRepresentation
        {
            Id = "muxed", Url = new Uri("https://cdn.example.com/video.mp4"),
            Content = StreamContent.VideoAndAudio, Container = "mp4", VideoCodec = "h264", AudioCodec = "aac"
        };
        var selectedEnglish = new SubtitleTrack(new Uri("https://cdn.example.com/captions/a-en.vtt"), "en", "English", "vtt");
        SubtitleTrack[] subtitles =
        [
            new(new Uri("https://cdn.example.com/captions/0-en.ass"), "en", "English styled", "ass"),
            new(new Uri("https://cdn.example.com/captions/z-en.srt"), "en", "English alternate", "srt"),
            selectedEnglish,
            new(new Uri("https://cdn.example.com/captions/fr.ass"), "fr", "French", "ass"),
            new(new Uri("http://127.0.0.1/captions/de.srt"), "de", "German local", "srt")
        ];
        SubtitleTrack[] pickerOptions = MediaTransferBridge.SelectableSubtitleTracks(subtitles);
        Assert.Equal(new[] { "en" }, pickerOptions.Select(track => track.Language));
        Assert.Equal(selectedEnglish.Url, Assert.Single(pickerOptions).Url);

        var item = new MediaItem
        {
            SourceUrl = new Uri("https://video.example.com/watch/one"), Provider = "test", MediaId = "one",
            Title = "One", Representations = [stream], Subtitles = subtitles
        };
        var prepared = MediaTransferBridge.Prepare(item, FormatPreferences.BestQuality with
        {
            SubtitleLanguages = ["en", "fr", "de"]
        });

        Assert.Null(prepared.Error);
        Assert.Equal(JobKind.Http, prepared.Choice!.Kind);
        Assert.Equal(selectedEnglish.Url, Assert.Single(prepared.Choice.SubtitleTracks!).Url);
        Assert.Contains("saved as separate files", prepared.Choice.SubtitleNotice,
            StringComparison.OrdinalIgnoreCase);
        MediaDownloadChoice[] jobs = [.. MediaTransferBridge.ExpandSubtitleChoices([prepared.Choice])];
        Assert.Equal(2, jobs.Length);
        Assert.Equal(selectedEnglish.Url.AbsoluteUri, jobs[1].Url);
    }

    [Fact]
    public void MediaTransferBridge_PreparesSeparateDashRenditionsAsOneNativeMerge()
    {
        var video = new MediaRepresentation
        {
            Id = "dash-video-720", Url = new Uri("https://cdn.example.com/manifest.mpd"), Protocol = StreamProtocol.Dash,
            Content = StreamContent.VideoOnly, Container = "mp4", VideoCodec = "h264", Height = 720,
            Segments = DashSegments("video")
        };
        var audio = new MediaRepresentation
        {
            Id = "dash-audio-main", Url = new Uri("https://cdn.example.com/manifest.mpd"), Protocol = StreamProtocol.Dash,
            Content = StreamContent.AudioOnly, Container = "m4a", AudioCodec = "aac", Segments = DashSegments("audio")
        };
        var item = new MediaItem
        {
            SourceUrl = new Uri("https://video.example.com/watch/one"), Provider = "dash", MediaId = "one", Title = "One",
            Duration = TimeSpan.FromSeconds(6), Representations = [video, audio]
        };

        var prepared = MediaTransferBridge.Prepare(item, FormatPreferences.BestQuality);

        Assert.Null(prepared.Error);
        Assert.Equal(JobKind.Merge, prepared.Choice?.Kind);
        Assert.True(MediaMergePlan.TryParse(prepared.Choice?.MediaPlanJson, allowPrivate: false, out MediaMergePlan plan, out string error), error);
        Assert.Collection(plan.Tracks,
            track => { Assert.Equal("dash", track.Source?.Protocol); Assert.True(track.Source?.Dash?.RequireVideo); },
            track => { Assert.Equal("dash", track.Source?.Protocol); Assert.True(track.Source?.Dash?.RequireAudio); });

        var clipped = MediaTransferBridge.Prepare(item, FormatPreferences.BestQuality,
            clipStartSeconds: 1.1, clipEndSeconds: 2.2);
        Assert.Null(clipped.Error);
        Assert.True(MediaMergePlan.TryParse(clipped.Choice?.MediaPlanJson, false, out MediaMergePlan clippedPlan, out error), error);
        Assert.Equal(new MediaTimeRange(1.1, 2.2), clippedPlan.ClipRange);
        Assert.All(clippedPlan.Tracks, track => Assert.All(track.Source!.Dash!.Fragments,
            fragment => Assert.Equal(1d, fragment.DurationSeconds!.Value)));
        Assert.Equal(new double?[] { 0, 1, 2 }, clippedPlan.Tracks[0].Source!.Dash!.Fragments.Select(fragment => fragment.StartSeconds));
        Assert.True(MediaTransferBridge.SupportsTimeRange(clipped.Choice!));
    }

    [Fact]
    public void HlsTransportStreams_OnlyOfferTheH264AacMatroskaPath()
    {
        var video = new MediaRepresentation
        {
            Id = "v", Url = new Uri("https://cdn.example.com/video.m3u8"), Protocol = StreamProtocol.Hls,
            Content = StreamContent.VideoOnly, Container = "ts", VideoCodec = "h264"
        };
        var audio = new MediaRepresentation
        {
            Id = "a", Url = new Uri("https://cdn.example.com/audio.m3u8"), Protocol = StreamProtocol.Hls,
            Content = StreamContent.AudioOnly, Container = "ts", AudioCodec = "aac"
        };
        Assert.Equal("mkv", MergeCapability.MergeContainer(video, audio));
        Assert.Null(MergeCapability.MergeContainer(video, audio with { AudioCodec = "opus" }));
        Assert.Null(MergeCapability.MergeContainer(video with { Protocol = StreamProtocol.Http, FileSize = 100 }, audio));
    }

    private static SegmentPlan DashSegments(string id) => new()
    {
        InitializationUrl = new Uri($"https://cdn.example.com/{id}-init.mp4"), IsFragmentedMp4 = true,
        Segments = Enumerable.Range(1, 3).Select(i => new MediaSegment(
            new Uri($"https://cdn.example.com/{id}-{i}.m4s"), 1, StartSeconds: i - 1)).ToArray()
    };

    [Theory]
    [InlineData("http", "merge.beforeSwap", false)]
    [InlineData("http", "merge.afterTracksMove", false)]
    [InlineData("hls", "merge.afterOutputMove", false)]
    [InlineData("http", "merge.afterOutputMove", true)]
    [InlineData("dash", "merge.afterTracksMove", false)]
    public async Task Merge_recovers_each_durable_swap_state_without_fetching_again(string protocol, string point, bool changedCreationTime)
    {
        await using var server = new FaultServer();
        await server.StartAsync();
        MediaMergePlan plan = SwapTestPlan(server, protocol);
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new Harness(name =>
        {
            if (name != point) return;
            interrupted.TrySetResult();
            throw new FailpointCrash(point);
        });
        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "resume-merge.mp4",
            MediaPlanJson: plan.ToJson(), Kind: JobKind.Merge));
        Assert.True(added.Ok, added.Message);
        await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(12));
        int requests = server.Requests.Values.Sum(items => items.Count);
        string partial = h.Engine.Snapshot(added.JobId)!.PartialPath;
        string muxed = point == "merge.afterOutputMove" ? partial : partial + ".merging";
        byte[] expected = await File.ReadAllBytesAsync(muxed);
        if (changedCreationTime)
            File.SetCreationTimeUtc(muxed, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        h.Restart();

        JobSnapshot done = await h.WaitAsync(added.JobId,
            job => job.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        Assert.Equal(JobState.Completed, done.State);
        Assert.Equal(requests, server.Requests.Values.Sum(items => items.Count));
        Assert.Equal(expected, await File.ReadAllBytesAsync(done.FinalPath!));
        if (protocol == "http")
        {
            using var video = new MemoryStream(server.Extra["/m/video.mp4"]);
            using var audio = new MemoryStream(server.Extra["/m/audio.m4a"]);
            using var published = File.OpenRead(done.FinalPath!);
            MediaMerger.Validate(published, published.Length, [Track(video, TrackKind.Video), Track(audio, TrackKind.Audio)], default);
        }
        else Assert.Equal(2, ValidateSegmentedOutput(done.FinalPath!).TrackCount);
        Assert.Single(h.Files(), path => path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Merge_preserves_an_unrelated_partial_that_arrives_during_an_interrupted_swap()
    {
        await using var server = new FaultServer();
        await server.StartAsync();
        MediaMergePlan plan = SwapTestPlan(server, "http");
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var h = new Harness(name =>
        {
            if (name != "merge.afterTracksMove") return;
            interrupted.TrySetResult();
            throw new FailpointCrash(name);
        });
        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "blocked-merge.mp4",
            MediaPlanJson: plan.ToJson(), Kind: JobKind.Merge));
        Assert.True(added.Ok, added.Message);
        await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(12));
        string partial = h.Engine.Snapshot(added.JobId)!.PartialPath;
        byte[] tracks = await File.ReadAllBytesAsync(partial + ".tracks");
        byte[] staged = await File.ReadAllBytesAsync(partial + ".merging");
        await File.WriteAllTextAsync(partial, "unrelated file");

        h.Restart();

        JobSnapshot stopped = await h.WaitForStateAsync(added.JobId, JobState.NeedsAttention);
        Assert.Equal("merge-integrity", stopped.Reason);
        Assert.Equal("unrelated file", await File.ReadAllTextAsync(partial));
        Assert.Equal(tracks, await File.ReadAllBytesAsync(partial + ".tracks"));
        Assert.Equal(staged, await File.ReadAllBytesAsync(partial + ".merging"));
        Assert.Null(stopped.FinalPath);
    }

    private static MediaMergePlan SwapTestPlan(FaultServer server, string protocol)
    {
        if (protocol != "http") return CreateSegmentedPlan(server, protocol);
        byte[] video = server.Extra["/m/video.mp4"] = Fixture("video-only.mp4");
        byte[] audio = server.Extra["/m/audio.m4a"] = AacFmp4();
        return new MediaMergePlan
        {
            Provider = "test", MediaId = "swap", OutputContainer = "mp4", RequireVideo = true,
            Tracks =
            [
                new MergeTrack("video", "v1", server.Url("/m/video.mp4"), video.Length, "mp4", "h264", "v-id"),
                new MergeTrack("audio", "a1", server.Url("/m/audio.m4a"), audio.Length, "m4a", "aac", "a-id")
            ]
        };
    }

    [Fact]
    public async Task MergeJob_DownloadsBothTracks_MergesAndPublishesOneValidatedFile()
    {
        await using var server = new FaultServer();
        server.Extra["/m/video.mp4"] = Fixture("video-only.mp4");
        server.Extra["/m/audio.m4a"] = AacFmp4();
        await server.StartAsync();
        using var h = new Harness();
        var plan = new MediaMergePlan
        {
            Provider = "test", MediaId = "m1", OutputContainer = "mp4", RequireVideo = true,
            Metadata = new MediaMergeMetadata
            {
                Title = "Merged sample", Uploader = "VESPER", Description = "Saved through the merge job.",
                Chapters = [new MediaMergeChapter("Start", TimeSpan.Zero)]
            },
            Tracks =
            [
                new MergeTrack("video", "v1", server.Url("/m/video.mp4"), server.Extra["/m/video.mp4"].Length, "mp4", "h264", "v-id"),
                new MergeTrack("audio", "a1", server.Url("/m/audio.m4a"), server.Extra["/m/audio.m4a"].Length, "m4a", "aac", "a-id")
            ]
        };
        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "merged.mp4", Kind: JobKind.Merge,
            MediaPlanJson: plan.ToJson(), MediaProvider: "test", MediaId: "m1"));
        Assert.True(added.Ok, added.Message);
        JobSnapshot done = await h.WaitAsync(added.JobId, s => s.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        Assert.True(done.State == JobState.Completed, $"{done.State} {done.Reason}: {done.Message}");
        using (var fs = File.OpenRead(done.FinalPath!))
        {
            var tracks = MediaMerger.Demux(fs, fs.Length, default);
            Assert.Equal([TrackKind.Video, TrackKind.Audio], tracks.Select(t => t.Kind));
            MediaMergeMetadata metadata = Mp4Demuxer.ReadMetadata(fs, fs.Length);
            Assert.Equal("Merged sample", metadata.Title);
            Assert.Equal("VESPER", metadata.Uploader);
            Assert.Equal("Saved through the merge job.", metadata.Description);
            Assert.Equal("Start", Assert.Single(metadata.Chapters).Title);
        }
        Assert.False(File.Exists(done.PartialPath + ".tracks"));
        Assert.Contains(server.RangeHeaders, r => r.StartsWith("/m/audio.m4a ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MergeJob_EmbedsMetadataAndChaptersInMatroska()
    {
        await using var server = new FaultServer();
        server.Extra["/m/video.mp4"] = Fixture("video-only.mp4");
        server.Extra["/m/audio.webm"] = Fixture("muxed.webm");
        server.Extra["/m/cover.png"] = TinyPng();
        await server.StartAsync();
        using var h = new Harness();
        var plan = new MediaMergePlan
        {
            Provider = "test", MediaId = "chaptered", OutputContainer = "mkv", RequireVideo = true,
            Metadata = new MediaMergeMetadata
            {
                Title = "Chaptered sample", Uploader = "VESPER", Description = "Saved through a resumable merge job.",
                Chapters = [new MediaMergeChapter("Beginning", TimeSpan.Zero)]
            },
            Tracks =
            [
                new MergeTrack("video", "v1", server.Url("/m/video.mp4"), server.Extra["/m/video.mp4"].Length, "mp4", "h264", "v-id"),
                new MergeTrack("audio", "a1", server.Url("/m/audio.webm"), server.Extra["/m/audio.webm"].Length, "webm", "opus", "a-id")
            ]
        };
        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "chaptered.mkv", Kind: JobKind.Merge,
            MediaPlanJson: plan.ToJson(), MediaProvider: "test", MediaId: "chaptered",
            MediaThumbnailUrl: server.Url("/m/cover.png")));
        Assert.True(added.Ok, added.Message);
        AddResult duplicate = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "chaptered.mkv", Kind: JobKind.Merge,
            MediaPlanJson: (plan with { Metadata = plan.Metadata with { Title = "Updated title" } }).ToJson(),
            MediaProvider: "test", MediaId: "chaptered"));
        Assert.Equal(AddStatus.Duplicate, duplicate.Status);

        JobSnapshot done = await h.WaitAsync(added.JobId, snapshot => snapshot.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        Assert.Equal(JobState.Completed, done.State);
        using var output = File.OpenRead(done.FinalPath!);
        MediaMergeMetadata stored = WebmDemuxer.ReadMetadata(output, output.Length);
        Assert.Equal("Chaptered sample", stored.Title);
        Assert.Equal("VESPER", stored.Uploader);
        Assert.Equal("Saved through a resumable merge job.", stored.Description);
        Assert.Equal([new MediaMergeChapter("Beginning", TimeSpan.Zero)], stored.Chapters);
        Assert.Equal(Payloads.Sha256(TinyPng()), Assert.IsType<MediaThumbnail>(WebmDemuxer.ReadThumbnail(output, output.Length)).Sha256);
        FaultServer.ObservedHeaders thumbnailRequest = Assert.Single(server.RequestsFor("/m/cover.png"));
        Assert.Null(thumbnailRequest.Cookie);
        Assert.Null(thumbnailRequest.Authorization);
        Assert.Null(thumbnailRequest.Referer);

        MediaMergePlan noCoverPlan = plan with { MediaId = "chaptered-no-cover" };
        AddResult noCoverAdded = h.Engine.Add(new AddRequest(noCoverPlan.Tracks[0].Url, FileName: "chaptered-no-cover.mkv",
            Kind: JobKind.Merge, MediaPlanJson: noCoverPlan.ToJson(), MediaThumbnailUrl: server.Url("/notfound")));
        Assert.True(noCoverAdded.Ok, noCoverAdded.Message);
        JobSnapshot noCoverDone = await h.WaitAsync(noCoverAdded.JobId,
            snapshot => snapshot.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        Assert.Equal(JobState.Completed, noCoverDone.State);
        using var noCoverOutput = File.OpenRead(noCoverDone.FinalPath!);
        Assert.Null(WebmDemuxer.ReadThumbnail(noCoverOutput, noCoverOutput.Length));
    }

    [Fact]
    public async Task MergeJob_EmbedsValidatedSrtInMatroskaAndPreservesMediaSamples()
    {
        await using var server = new FaultServer();
        byte[] videoBytes = Fixture("video-only.mp4");
        byte[] audioBytes = AacFmp4();
        byte[] subtitleBytes = Encoding.UTF8.GetBytes("1\n00:00:00,500 --> 00:00:01,750\nFirst cue\n\n"
            + "2\n00:00:02,000 --> 00:00:02,900\nSecond cue\n");
        server.Extra["/m/video.mp4"] = videoBytes;
        server.Extra["/m/audio.m4a"] = audioBytes;
        server.Extra["/m/en.srt"] = subtitleBytes;
        await server.StartAsync();
        using var h = new Harness();
        var plan = new MediaMergePlan
        {
            Version = 3,
            Provider = "test",
            MediaId = "embedded-srt",
            OutputContainer = "mkv",
            RequireAudio = true,
            RequireVideo = true,
            Tracks =
            [
                new MergeTrack("video", "v1", server.Url("/m/video.mp4"), videoBytes.Length, "mp4", "h264", "video-id"),
                new MergeTrack("audio", "a1", server.Url("/m/audio.m4a"), audioBytes.Length, "m4a", "aac", "audio-id")
            ],
            Subtitles = [new MergeSubtitle(server.Url("/m/en.srt"), "srt", "en-US", "English")]
        };

        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "embedded-srt.mkv",
            Kind: JobKind.Merge, MediaPlanJson: plan.ToJson(), MediaProvider: plan.Provider, MediaId: plan.MediaId));
        Assert.True(added.Ok, added.Message);
        JobSnapshot done = await h.WaitAsync(added.JobId,
            snapshot => snapshot.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        Assert.Equal(JobState.Completed, done.State);

        using var videoSource = new MemoryStream(videoBytes);
        using var audioSource = new MemoryStream(audioBytes);
        DemuxedTrack videoTrack = Track(videoSource, TrackKind.Video);
        DemuxedTrack audioTrack = Track(audioSource, TrackKind.Audio);
        double duration = Math.Max(videoTrack.DurationSeconds, audioTrack.DurationSeconds);
        ParsedSubtitle expectedSubtitle = TextSubtitleParser.Parse(subtitleBytes, "srt", "en-US", "English", duration);
        using MemoryStream expectedSubtitleSource = expectedSubtitle.Source;
        var expected = new List<(DemuxedTrack Track, Stream Source)>
        {
            (videoTrack, videoSource), (audioTrack, audioSource), (expectedSubtitle.Track, expectedSubtitleSource)
        };
        using var published = File.OpenRead(done.FinalPath!);
        List<DemuxedTrack> tracks = MediaMerger.Demux(published, published.Length, default);
        Assert.Equal([TrackKind.Video, TrackKind.Audio, TrackKind.Subtitle], tracks.Select(track => track.Kind));
        Assert.Equal("en-US", tracks[2].Language);
        Assert.Equal("English", tracks[2].Name);
        Assert.Equal(2, tracks[2].Samples.Count);
        MediaMerger.ValidateRemux(published, published.Length, expected, default);
        Assert.False(File.Exists(done.PartialPath + ".tracks"));
    }

    [Fact]
    public async Task InvalidEmbeddedSubtitleIsSkippedAndMediaStillPublishes()
    {
        await using var server = new FaultServer();
        byte[] videoBytes = Fixture("video-only.mp4");
        byte[] audioBytes = AacFmp4();
        server.Extra["/m/video.mp4"] = videoBytes;
        server.Extra["/m/audio.m4a"] = audioBytes;
        server.Extra["/m/bad.srt"] = Encoding.UTF8.GetBytes("1\nnot a timestamp\nBroken cue\n");
        await server.StartAsync();
        using var h = new Harness();
        var plan = new MediaMergePlan
        {
            Version = 3,
            Provider = "test",
            MediaId = "bad-embedded-srt",
            OutputContainer = "mkv",
            RequireAudio = true,
            RequireVideo = true,
            Tracks =
            [
                new MergeTrack("video", "v1", server.Url("/m/video.mp4"), videoBytes.Length, "mp4", "h264", "video-id"),
                new MergeTrack("audio", "a1", server.Url("/m/audio.m4a"), audioBytes.Length, "m4a", "aac", "audio-id")
            ],
            Subtitles = [new MergeSubtitle(server.Url("/m/bad.srt"), "srt", "en", "English")]
        };

        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "bad-embedded-srt.mkv",
            Kind: JobKind.Merge, MediaPlanJson: plan.ToJson()));
        Assert.True(added.Ok, added.Message);
        JobSnapshot stopped = await h.WaitAsync(added.JobId,
            snapshot => snapshot.State is JobState.NeedsAttention or JobState.Failed
                || snapshot.State == JobState.Completed && snapshot.Message.Contains("not embedded", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(JobState.Completed, stopped.State);
        Assert.NotNull(stopped.FinalPath);
        Assert.Contains("not embedded", stopped.Message, StringComparison.OrdinalIgnoreCase);
        using var published = File.OpenRead(stopped.FinalPath!);
        Assert.DoesNotContain(MediaMerger.Demux(published, published.Length, default), track => track.Kind == TrackKind.Subtitle);
    }

    [Fact]
    public async Task MatroskaTrackLimitLeavesExcessSubtitleSidecarsAndPublishesMedia()
    {
        await using var server = new FaultServer();
        byte[] videoBytes = Fixture("video-only.mp4");
        byte[] audioBytes = AacFmp4();
        byte[] subtitleBytes = Encoding.UTF8.GetBytes("1\n00:00:00,100 --> 00:00:00,500\nCaption\n");
        server.Extra["/m/video.mp4"] = videoBytes;
        server.Extra["/m/audio.m4a"] = audioBytes;
        await server.StartAsync();
        string[] languages = ["en", "fr", "de", "es", "it", "pt", "nl"];
        SubtitleTrack[] subtitleTracks = languages.Select(language =>
        {
            string path = $"/m/captions/{language}.srt";
            server.Extra[path] = subtitleBytes;
            return new SubtitleTrack(new Uri(server.Url(path)), language, language, "srt");
        }).ToArray();
        using var h = new Harness();
        var plan = new MediaMergePlan
        {
            Version = 3,
            Provider = "test",
            MediaId = "subtitle-track-limit",
            OutputContainer = "mkv",
            RequireAudio = true,
            RequireVideo = true,
            Tracks =
            [
                new MergeTrack("video", "v1", server.Url("/m/video.mp4"), videoBytes.Length, "mp4", "h264", "video-id"),
                new MergeTrack("audio", "a1", server.Url("/m/audio.m4a"), audioBytes.Length, "m4a", "aac", "audio-id")
            ],
            Subtitles = subtitleTracks.Select(track => new MergeSubtitle(track.Url.AbsoluteUri, "srt", track.Language, track.Name)).ToArray()
        };
        var choice = new MediaDownloadChoice(plan.Tracks[0].Url, "subtitle-track-limit.mkv", JobKind.Merge, null, null,
            MediaPlanJson: plan.ToJson(), SubtitleTracks: subtitleTracks);
        Assert.Equal(8, MediaTransferBridge.ExpandSubtitleChoices([choice]).Count);

        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "subtitle-track-limit.mkv",
            Kind: JobKind.Merge, MediaPlanJson: plan.ToJson()));
        Assert.True(added.Ok, added.Message);
        JobSnapshot done = await h.WaitAsync(added.JobId, snapshot =>
            snapshot.State is JobState.NeedsAttention or JobState.Failed
            || snapshot.State == JobState.Completed && snapshot.Message.Contains("supports at most 8 total tracks", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(JobState.Completed, done.State);
        Assert.Contains("1 selected subtitle remains separate", done.Message, StringComparison.OrdinalIgnoreCase);
        using var published = File.OpenRead(done.FinalPath!);
        List<DemuxedTrack> tracks = MediaMerger.Demux(published, published.Length, default);
        Assert.Equal(MediaMerger.MaxTrackCount, tracks.Count);
        Assert.Equal(6, tracks.Count(track => track.Kind == TrackKind.Subtitle));
    }

    [Fact]
    public async Task MergeJob_EmbedsSrtFromOneMuxedSourceTrack()
    {
        await using var server = new FaultServer();
        byte[] muxedBytes = Fixture("muxed.webm");
        byte[] subtitleBytes = Encoding.UTF8.GetBytes("1\n00:00:00,250 --> 00:00:01,000\nMuxed source cue\n");
        server.Extra["/m/source.webm"] = muxedBytes;
        server.Extra["/m/en.srt"] = subtitleBytes;
        await server.StartAsync();
        using var h = new Harness();
        var plan = new MediaMergePlan
        {
            Version = 3,
            Provider = "test",
            MediaId = "embedded-muxed-srt",
            OutputContainer = "mkv",
            RequireAudio = true,
            RequireVideo = true,
            Tracks = [new MergeTrack("muxed", "source", server.Url("/m/source.webm"), muxedBytes.Length, "webm", "vp9", "source-id")],
            Subtitles = [new MergeSubtitle(server.Url("/m/en.srt"), "srt", "en", "English")]
        };

        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "embedded-muxed-srt.mkv",
            Kind: JobKind.Merge, MediaPlanJson: plan.ToJson()));
        Assert.True(added.Ok, added.Message);
        JobSnapshot done = await h.WaitAsync(added.JobId,
            snapshot => snapshot.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        Assert.Equal(JobState.Completed, done.State);

        using var source = new MemoryStream(muxedBytes);
        List<DemuxedTrack> sourceTracks = MediaMerger.Demux(source, source.Length, default);
        double duration = sourceTracks.Where(track => track.Kind is TrackKind.Video or TrackKind.Audio)
            .Max(track => track.DurationSeconds);
        ParsedSubtitle expectedSubtitle = TextSubtitleParser.Parse(subtitleBytes, "srt", "en", "English", duration);
        using MemoryStream expectedSubtitleSource = expectedSubtitle.Source;
        var expected = sourceTracks.Select(track => (Track: track, Source: (Stream)source))
            .Append((expectedSubtitle.Track, (Stream)expectedSubtitleSource)).ToArray();
        using var published = File.OpenRead(done.FinalPath!);
        Assert.Equal(3, MediaMerger.Demux(published, published.Length, default).Count);
        MediaMerger.ValidateRemux(published, published.Length, expected, default);
    }

    [Fact]
    public async Task MergeJob_EmbedsSrtAsValidatedTx3gInMp4()
    {
        await using var server = new FaultServer();
        byte[] videoBytes = Fixture("video-only.mp4");
        byte[] audioBytes = AacFmp4();
        byte[] subtitleBytes = Encoding.UTF8.GetBytes("1\n00:00:00,100 --> 00:00:00,300\nHello\n");
        server.Extra["/m/video.mp4"] = videoBytes;
        server.Extra["/m/audio.m4a"] = audioBytes;
        server.Extra["/m/en.srt"] = subtitleBytes;
        await server.StartAsync();
        using var h = new Harness();
        var plan = new MediaMergePlan
        {
            Version = 3,
            Provider = "test",
            MediaId = "embedded-tx3g",
            OutputContainer = "mp4",
            RequireAudio = true,
            RequireVideo = true,
            Tracks =
            [
                new MergeTrack("video", "v1", server.Url("/m/video.mp4"), videoBytes.Length, "mp4", "h264", "video-id"),
                new MergeTrack("audio", "a1", server.Url("/m/audio.m4a"), audioBytes.Length, "m4a", "aac", "audio-id")
            ],
            Subtitles = [new MergeSubtitle(server.Url("/m/en.srt"), "srt", "en-US", "English")]
        };

        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "embedded-tx3g.mp4",
            Kind: JobKind.Merge, MediaPlanJson: plan.ToJson(), MediaProvider: plan.Provider, MediaId: plan.MediaId));
        Assert.True(added.Ok, added.Message);
        JobSnapshot done = await h.WaitAsync(added.JobId,
            snapshot => snapshot.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        Assert.Equal(JobState.Completed, done.State);

        using var videoSource = new MemoryStream(videoBytes);
        using var audioSource = new MemoryStream(audioBytes);
        DemuxedTrack videoTrack = Track(videoSource, TrackKind.Video);
        DemuxedTrack audioTrack = Track(audioSource, TrackKind.Audio);
        double duration = Math.Max(videoTrack.DurationSeconds, audioTrack.DurationSeconds);
        ParsedSubtitle expectedSubtitle = TextSubtitleParser.Parse(subtitleBytes, "srt", "en-US", "English", duration,
            outputContainer: "mp4", videoWidth: videoTrack.Width, videoHeight: videoTrack.Height);
        using MemoryStream expectedSubtitleSource = expectedSubtitle.Source;
        var expected = new List<(DemuxedTrack Track, Stream Source)>
        {
            (videoTrack, videoSource), (audioTrack, audioSource), (expectedSubtitle.Track, expectedSubtitleSource)
        };
        using var published = File.OpenRead(done.FinalPath!);
        List<DemuxedTrack> tracks = MediaMerger.Demux(published, published.Length, default);
        Assert.Equal([TrackKind.Video, TrackKind.Audio, TrackKind.Subtitle], tracks.Select(track => track.Kind));
        Assert.Equal("tx3g", tracks[2].Codec);
        MediaMerger.ValidateRemux(published, published.Length, expected, default);
    }

    [Fact]
    public async Task MergeJob_EmbedsMusicTagsAndCoverInM4a_AndKeepsGoingWhenCoverIsInvalid()
    {
        await using var server = new FaultServer();
        byte[] audio = AacFmp4();
        server.Extra["/m/song.m4a"] = audio;
        server.Extra["/m/song-no-cover.m4a"] = audio;
        server.Extra["/m/cover.png"] = TinyPng();
        server.Extra["/m/bad-cover.png"] = Payloads.Make(128, 12);
        await server.StartAsync();
        using var h = new Harness();

        async Task<(JobSnapshot Job, MediaMergePlan Plan)> AddAndWait(string id, string audioPath, string coverPath, string name)
        {
            var plan = new MediaMergePlan
            {
                Provider = "bandcamp", MediaId = id, OutputContainer = "m4a",
                Metadata = new MediaMergeMetadata
                {
                    Title = "Song One", Artist = "Fixture Band", Album = "Fixture Album",
                    AlbumArtist = "Fixture Band", TrackNumber = 2, DiscNumber = 1, ReleaseDate = "2024-03-12"
                },
                Tracks = [new MergeTrack("audio", "mp3-128", server.Url(audioPath), audio.Length, "m4a", "aac", id)]
            };
            AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: name, Kind: JobKind.Merge,
                MediaProvider: "bandcamp", MediaId: id, MediaPlanJson: plan.ToJson(),
                MediaThumbnailUrl: server.Url(coverPath)));
            Assert.True(added.Ok, added.Message);
            JobSnapshot done = await h.WaitAsync(added.JobId,
                snapshot => snapshot.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
            Assert.Equal(JobState.Completed, done.State);
            return (done, plan);
        }

        var (withCover, expectedPlan) = await AddAndWait("song-cover", "/m/song.m4a", "/m/cover.png", "song-cover.m4a");
        using (var output = File.OpenRead(withCover.FinalPath!))
        {
            MediaMergeMetadata stored = Mp4Demuxer.ReadMetadata(output, output.Length);
            Assert.Equal(expectedPlan.Metadata, stored);
            Assert.Equal(Payloads.Sha256(TinyPng()), Assert.IsType<MediaThumbnail>(Mp4Demuxer.ReadThumbnail(output, output.Length)).Sha256);
            DemuxedTrack muxed = Assert.Single(MediaMerger.Demux(output, output.Length, default));
            using var source = new MemoryStream(audio);
            AssertSamePayloads(Track(source, TrackKind.Audio), source, muxed, output);
        }

        var (withoutCover, _) = await AddAndWait("song-no-cover", "/m/song-no-cover.m4a", "/m/bad-cover.png", "song-no-cover.m4a");
        using var noCoverOutput = File.OpenRead(withoutCover.FinalPath!);
        Assert.Null(Mp4Demuxer.ReadThumbnail(noCoverOutput, noCoverOutput.Length));
    }

    [Fact]
    public async Task MergeJob_WhoseAudioStreamHasNoAudio_IsNeverPublished()
    {
        await using var server = new FaultServer();
        server.Extra["/m/video.mp4"] = Fixture("video-only.mp4");
        await server.StartAsync();
        using var h = new Harness();
        long size = server.Extra["/m/video.mp4"].Length;
        var plan = new MediaMergePlan
        {
            Provider = "test", MediaId = "m2", OutputContainer = "mp4", RequireVideo = true,
            Tracks =
            [
                new MergeTrack("video", "v1", server.Url("/m/video.mp4"), size, "mp4", "h264"),
                new MergeTrack("audio", "a1", server.Url("/m/video.mp4") + "?as-audio", size, "m4a", "aac")
            ]
        };
        AddResult added = h.Engine.Add(new AddRequest(plan.Tracks[0].Url, FileName: "silent.mp4", Kind: JobKind.Merge, MediaPlanJson: plan.ToJson()));
        Assert.True(added.Ok, added.Message);
        JobSnapshot done = await h.WaitAsync(added.JobId, s => s.State is JobState.Completed or JobState.NeedsAttention or JobState.Failed);
        Assert.Equal(JobState.NeedsAttention, done.State);
        Assert.Equal("missing-audio", done.Reason);
        Assert.Null(done.FinalPath);
        Assert.True(File.Exists(done.PartialPath), "downloaded track data must be kept");
    }

    [Theory]
    [InlineData("video-only.mp4", "video/mp4", true)]
    [InlineData("muxed.webm", "video/webm", false)]
    [InlineData("quiet-track.webm", "audio/webm", false)]
    [InlineData("quiet-track-aac.m4a", "audio/mp4", false)]
    public async Task A_browser_range_hint_can_publish_the_verified_file(string name, string mime, bool minimumOnly)
    {
        await using var server = new FaultServer();
        const string path = "/media/complete";
        byte[] file = Fixture(name);
        server.Extra[path] = file;
        server.ExtraContentTypes[path] = mime;
        await server.StartAsync();
        const string origin = "http://media.example.test";
        string page = origin + "/player", url = origin + path;
        string extent = minimumOnly ? "observedMinimumLength" : "observedLength";
        long length = minimumOnly ? file.LongLength / 2 : file.LongLength;
        string frame = JsonSerializer.Serialize(new
        {
            v = BridgeProtocol.Version, id = "observed-range-001", type = "media-range-options", url = page,
            candidates = new[] { new Dictionary<string, object>
            {
                ["url"] = url, ["kind"] = "direct", ["mimeType"] = mime, ["observedETag"] = "\"x\"", [extent] = length
            } }
        });
        Assert.True(BridgeProtocol.TryParse(frame, out var request, out var error), error);
        BridgeMediaHint hint = Assert.Single(request.Candidates!);
        Assert.Equal(minimumOnly ? (long?)length : null, hint.ObservedMinimumLength);
        Assert.Equal(minimumOnly ? null : (long?)length, hint.ObservedLength);

        using var resolver = new DefaultMediaResolver(new ResolverOptions
        {
            AllowPrivateNetworks = true,
            ProxyAddress = new Uri(server.BaseUrl)
        });
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new Uri(page), Options = new DiscoveryOptions { ExactBrowserSource = true },
            Browser = new BrowserDiscoveryMessage
            {
                PageUrl = page, Schema = BrowserDiscoveryMessage.CurrentSchema,
                Candidates = [new BrowserMediaCandidate { Url = hint.Url, Kind = hint.Kind, MimeType = hint.MimeType,
                    ObservedLength = hint.ObservedLength, ObservedMinimumLength = hint.ObservedMinimumLength, ObservedETag = hint.ObservedETag }]
            }
        }, CancellationToken.None);
        Assert.True(result.Item is not null, result.Error?.Diagnostic);
        Assert.Equal(file.LongLength, Assert.Single(result.Item!.Representations).FileSize);
        var prepared = MediaTransferBridge.Prepare(result.Item, FormatPreferences.BestQuality);
        Assert.True(prepared.Choice is not null, prepared.Error);
        MediaDownloadChoice choice = prepared.Choice!;
        Assert.Equal(JobKind.Merge, choice.Kind);
        Assert.True(MediaMergePlan.TryParse(choice.MediaPlanJson, false, out var plan, out error), error);
        Assert.Equal("\"x\"", Assert.Single(plan.Tracks).ResourceETag);

        using var h = new Harness(proxyAddress: server.BaseUrl);
        var added = h.Engine.Add(new AddRequest(choice.Url, FileName: choice.FileName,
            Kind: choice.Kind, MediaPlanJson: choice.MediaPlanJson));
        Assert.True(added.Ok, added.Message);
        var done = await h.WaitAsync(added.JobId, job => job.State is
            JobState.Completed or JobState.NeedsAttention or JobState.Failed or JobState.NeedsLink);
        Assert.True(done.State == JobState.Completed, $"{done.State}: {done.Message}");
        using var input = new MemoryStream(file);
        using var output = File.OpenRead(done.FinalPath!);
        var sourceTracks = MediaMerger.Demux(input, input.Length, default);
        var finalTracks = MediaMerger.Demux(output, output.Length, default);
        Assert.Equal(sourceTracks.Count, finalTracks.Count);
        foreach (var track in sourceTracks)
            AssertSamePayloads(track, input, finalTracks.Single(t => t.Kind == track.Kind), output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Validatorless_browser_range_requires_exact_whole_digest_at_publication(bool changed)
    {
        await using var server = new FaultServer();
        const string path = "/media/complete.mp4";
        byte[] file = Fixture("video-only.mp4");
        server.Extra[path] = file;
        server.ExtraContentTypes[path] = "video/mp4";
        server.ExtraWithoutValidator[path] = true;
        await server.StartAsync();
        const string page = "http://media.example.test/player";
        const string url = "http://media.example.test" + path;
        using var resolver = new DefaultMediaResolver(new ResolverOptions
        {
            AllowPrivateNetworks = true, ProxyAddress = new Uri(server.BaseUrl)
        });
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new Uri(page), Options = new DiscoveryOptions { ExactBrowserSource = true },
            Browser = new BrowserDiscoveryMessage
            {
                PageUrl = page, Schema = BrowserDiscoveryMessage.CurrentSchema,
                Candidates = [new BrowserMediaCandidate { Url = url, Kind = "direct", MimeType = "video/mp4",
                    ObservedMinimumLength = file.Length / 2 }]
            }
        }, CancellationToken.None);
        Assert.True(result.Item is not null, result.Error?.Diagnostic);
        string identity = "sha256-v1:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file));
        Assert.Equal(identity, Assert.Single(result.Item!.Representations).ContentIdentity);
        var prepared = MediaTransferBridge.Prepare(result.Item, FormatPreferences.BestQuality);
        Assert.True(prepared.Choice is not null, prepared.Error);
        var choice = prepared.Choice!;
        Assert.True(MediaMergePlan.TryParse(choice.MediaPlanJson, false, out var plan, out var error), error);
        Assert.Equal(identity, Assert.Single(plan.Tracks).Identity);
        if (changed)
        {
            byte[] replacement = file.ToArray();
            replacement[^1] ^= 1;
            server.Extra[path] = replacement;
        }
        using var h = new Harness(proxyAddress: server.BaseUrl);
        var added = h.Engine.Add(new AddRequest(choice.Url, FileName: choice.FileName,
            Kind: choice.Kind, MediaPlanJson: choice.MediaPlanJson));
        Assert.True(added.Ok, added.Message);
        var done = await h.WaitAsync(added.JobId, job => job.State is
            JobState.Completed or JobState.NeedsAttention or JobState.Failed or JobState.NeedsLink);
        if (changed)
        {
            Assert.Equal(JobState.NeedsAttention, done.State);
            Assert.Equal("merge-integrity", done.Reason);
            Assert.Null(done.FinalPath);
            return;
        }
        Assert.True(done.State == JobState.Completed, $"{done.State}: {done.Message}");
        using var input = new MemoryStream(file);
        using var output = File.OpenRead(done.FinalPath!);
        var source = Assert.Single(MediaMerger.Demux(input, input.Length, default));
        var final = Assert.Single(MediaMerger.Demux(output, output.Length, default));
        AssertSamePayloads(source, input, final, output);
    }

    [Fact]
    public void Browser_group_range_hints_keep_each_members_own_extent_and_validator()
    {
        const string json = """
            {"v":2,"id":"observed-group-001","type":"media-group-options","url":"https://www.instagram.com/reel/example/","expectedPlaybackDuration":29.8,
             "candidates":[{"url":"https://video.fbcdn.net/v.mp4","kind":"direct","mimeType":"video/mp4","observedLength":99,"observedETag":"\"v\""},
              {"url":"https://video.fbcdn.net/a.mp4","kind":"direct","mimeType":"video/mp4","observedMinimumLength":20}]}
            """;
        Assert.True(BridgeProtocol.TryParse(json, out var request, out var error), error);
        Assert.Equal(2, request.Candidates!.Count);
        Assert.Equal(99, request.Candidates[0].ObservedLength);
        Assert.Equal("\"v\"", request.Candidates[0].ObservedETag);
        Assert.Equal(20, request.Candidates[1].ObservedMinimumLength);
        Assert.Equal(29.8, request.ExpectedPlaybackDuration);
        Assert.False(BridgeProtocol.TryParse(json.Replace("29.8", "0"), out _, out _));
        Assert.False(BridgeProtocol.TryParse(json.Replace("29.8", "86401"), out _, out _));
        Assert.False(BridgeProtocol.TryParse(json.Replace("\"observedMinimumLength\":20", "\"observedMinimumLength\":0"), out _, out _));
    }

    [Theory]
    [InlineData("media-range-options", "\"observedLength\":99,\"observedMinimumLength\":1")]
    [InlineData("media-range-options", "\"observedMinimumLength\":0")]
    [InlineData("media-range-options", "\"observedMinimumLength\":17179869185")]
    [InlineData("media-range-options", "\"observedMinimumLength\":\"99\"")]
    [InlineData("media-source-options", "\"observedMinimumLength\":99")]
    public void A_browser_range_hint_rejects_invalid_extent_fields(string type, string extent)
    {
        string validator = type == "media-range-options" ? "\"observedETag\":\"\\\"x\\\"\"," : "";
        string json = $$"""
            {"v":2,"id":"observed-range-002","type":"{{type}}","url":"https://example.com/player","candidates":[
              {"url":"https://media.example.com/file.mp4","kind":"direct",{{validator}}{{extent}}}
            ]}
            """;
        Assert.False(BridgeProtocol.TryParse(json, out _, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GenericMp4ClipChecksStrongResourceValidatorBeforeWriting(bool matching)
    {
        await using var server = new FaultServer();
        byte[] file = [.. Fixture("av-init.mp4"), .. Fixture("av-1.m4s"), .. Fixture("av-2.m4s"), .. Fixture("av-3.m4s")];
        server.Extra["/clip/verified.mp4"] = file;
        await server.StartAsync();
        string url = server.Url("/clip/verified.mp4");
        string tag = matching ? "\"x\"" : "\"wrong\"";
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        string identity = "http-v1:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(hash + "|" + tag + "|" + file.LongLength.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        var plan = new MediaMergePlan
        {
            Version = 3, OutputContainer = "mp4", RequireAudio = true, RequireVideo = true,
            ClipRange = new MediaTimeRange(0.1, 0.7),
            Tracks = [new MergeTrack("muxed","verified",url,file.Length,"mp4","h264",identity,
                ResourceETag:tag,ResourceUrlSha256:hash)]
        };
        using var h = new Harness();
        var added = h.Engine.Add(new AddRequest(url, FileName:"verified.mp4",Kind:JobKind.Merge,MediaPlanJson:plan.ToJson()));
        Assert.True(added.Ok, added.Message);
        var done = await h.WaitAsync(added.JobId,j=>j.State is JobState.Completed or JobState.NeedsAttention or JobState.NeedsLink or JobState.Failed);
        if (matching)
        {
            Assert.True(done.State == JobState.Completed, $"{done.State}: {done.Message}");
            using var output = File.OpenRead(done.FinalPath!);
            Assert.Equal(2, MediaMerger.Demux(output,output.Length,default).Count);
        }
        else
        {
            Assert.NotEqual(JobState.Completed,done.State);
            Assert.Null(done.FinalPath);
            Assert.Equal(0,done.CommittedBytes);
        }
    }
}
