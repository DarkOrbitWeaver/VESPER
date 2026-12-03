using System.Diagnostics;
using System.Reflection;
using Vesper.Engine;
using Xunit.Abstractions;

namespace Vesper.Tests;

public sealed class AcquisitionAuditRegressionTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Full_response_replay_charges_the_bandwidth_limit_for_saved_bytes_too()
    {
        await using var server = new FaultServer(1024 * 1024);
        await server.StartAsync();
        using var h = new Harness(tweak: options => options.MaxConcurrentJobs = 0);
        string url = server.Url("/norange");
        Guid id = h.Add(url, "replayed.bin", startNow: false);
        var snapshot = h.Engine.Snapshot(id)!;
        const int prefix = 896 * 1024;
        Directory.CreateDirectory(Path.GetDirectoryName(snapshot.PartialPath)!);
        await File.WriteAllBytesAsync(snapshot.PartialPath, server.V1[..prefix]);
        if (OperatingSystem.IsWindows()) h.OwnFixturePartial(id);
        var jobs = (Dictionary<Guid, DownloadJob>)typeof(DownloadEngine)
            .GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(h.Engine)!;
        h.Engine.UpdateJob(jobs[id], job =>
        {
            job.TotalBytes = server.V1.Length;
            job.Identity = IdentityLevel.StrongEtag;
            job.ETag = "\"p1\"";
            job.FinalResourceIdentity = HttpTransport.ResourceIdentity(new Uri(url));
            job.Extents.Add(new ByteRange(0, prefix));
        });
        h.Engine.GlobalLimiter.SetRate(256 * 1024);
        h.Engine.Options.MaxConcurrentJobs = 1;
        var elapsed = Stopwatch.StartNew();
        h.Engine.Resume(id);

        var result = await h.WaitAsync(id, job => job.State is JobState.Completed or JobState.NeedsAttention, seconds: 20);

        Assert.Equal(JobState.Completed, result.State);
        Assert.Equal(server.V1, await File.ReadAllBytesAsync(result.FinalPath!));
        Assert.Equal(1, server.Hits("/norange"));
        output.WriteLine($"Full-response replay elapsed: {elapsed.Elapsed.TotalSeconds:F3} seconds.");
        // Seed a known prefix rather than assuming how many bytes survive a TCP abort.
        // A full MiB at 256 KiB/s takes four seconds minus the 0.25-second burst.
        Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(3.4),
            $"Replay bypassed the global bandwidth cap: {elapsed.Elapsed.TotalSeconds:F3} seconds.");
    }
}