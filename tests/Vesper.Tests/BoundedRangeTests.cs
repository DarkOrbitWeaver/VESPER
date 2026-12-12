using Vesper.Engine;

namespace Vesper.Tests;

public sealed class BoundedRangeTests
{
    private const int MiB = 1024 * 1024;

    [Theory]
    [InlineData(2, 20, 30, 510, true)]
    [InlineData(2, 20, 150, 510, false)]
    [InlineData(2, 150, 20, 30, false)]
    [InlineData(2, 200, 20, 62, false)]
    [InlineData(1, 5, 20, 64, false)]
    [InlineData(2, 20, 20, 4, false)]
    [InlineData(2, 0, 20, 64, false)]
    public void Fast_path_requires_a_complete_fast_sample_and_meaningful_tail(
        int sampleMiB, int elapsedMs, int headerMs, int remainingMiB, bool expected)
    {
        Assert.Equal(expected, BoundedRangeQueue.PreferLegacyRamp(
            sampleMiB * (long)MiB, TimeSpan.FromMilliseconds(elapsedMs),
            TimeSpan.FromMilliseconds(headerMs), remainingMiB * (long)MiB));
    }

    [Fact]
    public void Concurrent_claims_cover_exactly_once_and_remain_bounded()
    {
        const long total = 512L * MiB + 17;
        var queue = new BoundedRangeQueue(2 * MiB, total);
        var claimed = new System.Collections.Concurrent.ConcurrentBag<ByteRange>();
        Parallel.For(0, 8, i =>
        {
            while (queue.TryClaim(i * 16d * MiB, 4, out var range))
                claimed.Add(range);
        });
        long offset = 2 * MiB;
        foreach (var range in claimed.OrderBy(r => r.Start))
        {
            Assert.Equal(offset, range.Start);
            Assert.InRange(range.Length, 1, 32L * MiB);
            offset = range.End;
        }
        Assert.Equal(total, offset);
    }

    [Fact]
    public void Lone_remaining_worker_drains_tail_without_artificial_fragmentation()
    {
        var queue = new BoundedRangeQueue(2 * MiB, 64L * MiB);
        Assert.True(queue.TryClaim(1, 1, out var a));
        Assert.Equal(32L * MiB, a.Length);
        Assert.True(queue.TryClaim(1, 1, out var b));
        Assert.Equal(a.End, b.Start);
        Assert.Equal(30L * MiB, b.Length);
        Assert.False(queue.TryClaim(1, 1, out _));
    }

    [Fact]
    public async Task Competing_same_host_job_uses_existing_scheduler_and_both_outputs_are_exact()
    {
        await using var server = new FaultServer(24 * MiB);
        await server.StartAsync();
        using var h = new Harness(tweak: options =>
        {
            options.MaxConnectionsPerJob = 4;
            options.MaxJobsPerHost = 2;
            options.EnableBoundedRangeScheduler = true;
        });
        Guid first = h.Add(server.Url("/paced"), "first.bin", sha256: Payloads.Sha256(server.V1));
        await h.WaitAsync(first, s => s.State == JobState.Downloading && s.CommittedBytes > 0);
        Guid second = h.Add(server.Url("/file"), "second.bin", sha256: Payloads.Sha256(server.V1));
        JobSnapshot done = await h.WaitForStateAsync(second, JobState.Completed, 45);
        Assert.Equal(server.V1, await File.ReadAllBytesAsync(done.FinalPath!));
        Assert.Equal("/file bytes=0-", server.RangeHeaders.First(x => x.StartsWith("/file ")));
        done = await h.WaitForStateAsync(first, JobState.Completed, 45);
        Assert.Equal(server.V1, await File.ReadAllBytesAsync(done.FinalPath!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fresh_parallel_requests_are_disjoint_bounded_and_byte_exact(bool buffered)
    {
        await using var server = new FaultServer(24 * MiB);
        await server.StartAsync();
        using var h = new Harness(tweak: options =>
        {
            options.MaxConnectionsPerJob = 4;
            options.EnableBoundedRangeScheduler = true;
            options.EnableBufferedRangeWrites = buffered;
        });
        Guid id = h.Add(server.Url("/paced"), "bounded.bin", sha256: Payloads.Sha256(server.V1));
        JobSnapshot done = await h.WaitForStateAsync(id, JobState.Completed, 45);
        Assert.True(done.Sha256Verified);
        Assert.Equal(Payloads.Sha256(server.V1), Payloads.Sha256(await File.ReadAllBytesAsync(done.FinalPath!)));
        var headers = server.RangeHeaders.ToArray();
        Assert.Equal("/paced bytes=0-2097151", headers[0]);
        Assert.True(headers.Length >= 4);
        var ranges = headers.Select(h =>
        {
            string[] ends = h.Split('=')[1].Split('-');
            Assert.Equal(2, ends.Length);
            return new ByteRange(long.Parse(ends[0]), long.Parse(ends[1]) + 1);
        }).OrderBy(r => r.Start).ToArray();
        long next = 0;
        foreach (var range in ranges)
        {
            Assert.Equal(next, range.Start);
            Assert.InRange(range.Length, 1, 32L * MiB);
            next = range.End;
        }
        Assert.Equal(server.V1.LongLength, next);
        Assert.Equal(0, h.Engine.HttpBuffers.ActiveBytes);
    }

    [Theory]
    [InlineData("/noetag")]
    [InlineData("/norange")]
    [InlineData("/range-forbidden")]
    [InlineData("/bounded-ignore-later")]
    [InlineData("/bounded-short-first")]
    public async Task Legacy_response_and_interruption_fallback_preserves_bytes(string route)
    {
        await using var server = new FaultServer(5 * MiB);
        await server.StartAsync();
        using var h = new Harness(tweak: options =>
        {
            options.MaxConnectionsPerJob = 4;
            options.EnableBoundedRangeScheduler = true;
            options.EnableBufferedRangeWrites = true;
        });
        Guid id = h.Add(server.Url(route), "fallback.bin", sha256: Payloads.Sha256(server.V1));
        JobSnapshot done = await h.WaitForStateAsync(id, JobState.Completed, 45);
        Assert.True(done.Sha256Verified);
        Assert.Equal(server.V1, await File.ReadAllBytesAsync(done.FinalPath!));
        Assert.Equal("/" + route.TrimStart('/') + " bytes=0-2097151", server.RangeHeaders.First());
        Assert.Equal(0, h.Engine.HttpBuffers.ActiveBytes);
    }

    [Fact]
    public async Task Different_validator_on_sibling_cannot_publish_mixed_file()
    {
        await using var server = new FaultServer(8 * MiB);
        await server.StartAsync();
        using var h = new Harness(tweak: options =>
        {
            options.MaxConnectionsPerJob = 4;
            options.EnableBoundedRangeScheduler = true;
            options.EnableBufferedRangeWrites = true;
        });
        Guid id = h.Add(server.Url("/bounded-change"), "changed.bin");
        JobSnapshot stopped = await h.WaitForStateAsync(id, JobState.NeedsAttention, 30);
        Assert.Equal("changed", stopped.Reason);
        Assert.Null(stopped.FinalPath);
        Assert.Equal(0, h.Engine.HttpBuffers.ActiveBytes);
    }

    [Fact]
    public async Task Pause_and_resume_drains_writes_and_retains_only_exact_committed_bytes()
    {
        await using var server = new FaultServer(16 * MiB);
        await server.StartAsync();
        using var h = new Harness(tweak: options =>
        {
            options.MaxConnectionsPerJob = 4;
            options.EnableBoundedRangeScheduler = true;
            options.EnableBufferedRangeWrites = true;
        });
        Guid id = h.Add(server.Url("/paced"), "paused.bin", sha256: Payloads.Sha256(server.V1));
        await h.WaitAsync(id, s => s.CommittedBytes > 0 && s.State == JobState.Downloading);
        h.Engine.Pause(id);
        JobSnapshot paused = await h.WaitForStateAsync(id, JobState.Paused);
        Assert.InRange(paused.CommittedBytes, 1, server.V1.LongLength - 1);
        Assert.Equal(0, h.Engine.HttpBuffers.ActiveBytes);
        using (var store = JobStore.Open(Path.Combine(h.Data, "vesper.db")))
        {
            DownloadJob saved = Assert.Single(store.LoadAll());
            byte[] partial = await File.ReadAllBytesAsync(saved.PartialPath);
            Assert.Equal(paused.CommittedBytes, saved.Extents.TotalBytes);
            foreach (var range in saved.Extents.Ranges)
                Assert.True(partial.AsSpan((int)range.Start, (int)range.Length)
                    .SequenceEqual(server.V1.AsSpan((int)range.Start, (int)range.Length)));
        }
        h.Engine.StartNow(id);
        JobSnapshot done = await h.WaitForStateAsync(id, JobState.Completed, 45);
        Assert.Equal(server.V1, await File.ReadAllBytesAsync(done.FinalPath!));
    }

    [Fact]
    public async Task Small_complete_initial_range_needs_only_one_request()
    {
        await using var server = new FaultServer(MiB);
        await server.StartAsync();
        using var h = new Harness(tweak: options =>
        {
            options.MaxConnectionsPerJob = 4;
            options.EnableBoundedRangeScheduler = true;
            options.EnableBufferedRangeWrites = true;
        });
        Guid id = h.Add(server.Url("/file"), "small.bin");
        JobSnapshot done = await h.WaitForStateAsync(id, JobState.Completed);
        Assert.Equal(server.V1, await File.ReadAllBytesAsync(done.FinalPath!));
        Assert.Equal(1, server.Hits("/file"));
    }
}
