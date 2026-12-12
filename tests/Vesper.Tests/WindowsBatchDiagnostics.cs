using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Vesper.Engine;
using Xunit.Abstractions;

namespace Vesper.Tests;

// Opt-in, fresh isolated data/output per run, production durability and retry defaults.
// The fixture server shares the test process: CPU/working set are not desktop scores.
[Collection("Process handle checks")]
public sealed class WindowsBatchDiagnostics(ITestOutputHelper output)
{
    public sealed class DiagnosticFactAttribute : FactAttribute
    {
        public DiagnosticFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("VESPER_BATCH_DIAGNOSTICS") != "1")
                Skip = "Opt-in isolated Windows batch diagnostic.";
        }
    }

    private sealed class JobTimes
    {
        public long Submit, Returned, Resolving, FirstRead, Completed;
        public int SampledConnections;
        public string? FinalPath;
    }

    [DiagnosticFact]
    public async Task Twenty_file_admission_and_completion()
    {
        int mib = Environment.GetEnvironmentVariable("VESPER_BATCH_MIB") == "64" ? 64 : 16;
        int runs = int.TryParse(Environment.GetEnvironmentVariable("VESPER_BATCH_RUNS"), out int n)
            ? Math.Clamp(n, 1, 50) : 7;
        long cap = Environment.GetEnvironmentVariable("VESPER_BATCH_PACED") == "1" ? 16L * 1024 * 1024 : 0;
        const int jobs = 20;
        int size = mib * 1024 * 1024;
        await using var server = new FaultServer(size);
        await server.StartAsync();
        string expected = Payloads.Sha256(server.V1);
        bool compareFlush = Environment.GetEnvironmentVariable("VESPER_BATCH_FLUSH_AB") == "1";
        bool compareCadence = Environment.GetEnvironmentVariable("VESPER_BATCH_CADENCE_AB") == "1";
        bool compareGroups = Environment.GetEnvironmentVariable("VESPER_BATCH_GROUP_AB") == "1";
        bool compareCombined = Environment.GetEnvironmentVariable("VESPER_BATCH_COMBINED_AB") == "1";
        Assert.True((compareFlush ? 1 : 0) + (compareCadence ? 1 : 0) + (compareGroups ? 1 : 0) + (compareCombined ? 1 : 0) <= 1,
            "Select only one qualification mode.");
        int trial = -1;
        for (int pair = 0; pair <= runs; pair++)
        foreach (int parallelism in compareFlush ? (pair % 2 == 0 ? new[] { 0, 2 } : new[] { 2, 0 }) : new[] { 0 })
        foreach (bool coalescing in compareCadence ? (pair % 2 == 0 ? new[] { false, true } : new[] { true, false }) : new[] { false })
        foreach (bool grouped in (compareGroups || compareCombined) ? (pair % 2 == 0 ? new[] { false, true } : new[] { true, false }) : new[] { false })
        
        {
            int run = ++trial;
            string root = Path.Combine(Path.GetTempPath(), "vesper-batch-diagnostics-" + Guid.NewGuid().ToString("N"));
            var byId = new ConcurrentDictionary<Guid, JobTimes>();
            var byName = new ConcurrentDictionary<string, JobTimes>();
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int finished = 0;
            int flushes = 0;
            string[] paths = Enumerable.Range(0, jobs).Select(i => $"/batch-{run}-{i}").ToArray();
            foreach (string path in paths) server.Extra[path] = server.V1;
            try
            {
                using var engine = DownloadEngine.Start(new EngineOptions
                {
                    DataDirectory = Path.Combine(root, "data"),
                    DefaultFolder = Path.Combine(root, "files"),
                    AllowPrivateNetworks = true,
                    MaxConcurrentJobs = 8, MaxJobsPerHost = 8, MaxConnectionsPerJob = compareCombined ? 4 : 1,
                    EnableBoundedRangeScheduler = compareCombined && grouped,
                    EnableEnvelopeStorage = compareCombined && grouped,
                    GlobalLimitBytesPerSecond = cap,
                    CheckpointFlushParallelism = parallelism,
                    EnableBoundedCheckpointCoalescing = coalescing,
                    EnableGroupedCheckpoints = grouped,
                    // Grouped lane deliberately excludes failpoint callbacks; use
                    // identical uninstrumented flush paths in both arms of this A/B.
                    Failpoint = compareGroups || compareCombined ? null : name => { if (name == "checkpoint.afterFlush") Interlocked.Increment(ref flushes); },
                    FirstBodyRead = (id, ticks) =>
                    {
                        var times = byId.GetOrAdd(id, _ => new JobTimes());
                        Interlocked.CompareExchange(ref times.FirstRead, ticks, 0);
                    }
                });
                engine.JobChanged += snapshot =>
                {
                    if (!byName.TryGetValue(snapshot.FileName, out JobTimes? times)) return;
                    byId.TryAdd(snapshot.Id, times);
                    // The initial Queued event is raised before a runner starts.
                    if (snapshot.State == JobState.Resolving)
                        Interlocked.CompareExchange(ref times.Resolving, Stopwatch.GetTimestamp(), 0);
                    if (snapshot.State == JobState.Completed)
                    {
                        times.FinalPath = snapshot.FinalPath;
                        if (Interlocked.CompareExchange(ref times.Completed, Stopwatch.GetTimestamp(), 0) == 0
                            && Interlocked.Increment(ref finished) == jobs) complete.TrySetResult();
                    }
                };
                engine.Progress += snapshots =>
                {
                    foreach (var snapshot in snapshots)
                        if (byName.TryGetValue(snapshot.FileName, out var times))
                            times.SampledConnections = Math.Max(times.SampledConnections, snapshot.Connections);
                };
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < jobs; i++)
                {
                    string name = $"file-{i}.bin";
                    var times = new JobTimes { Submit = Stopwatch.GetTimestamp() };
                    byName[name] = times;
                    var added = engine.Add(new AddRequest(server.Url(paths[i]), FileName: name));
                    times.Returned = Stopwatch.GetTimestamp();
                    Assert.True(added.Ok, added.Message);
                    Assert.Same(times, byId[added.JobId]);
                }
                await complete.Task.WaitAsync(TimeSpan.FromMinutes(3));
                long end = byName.Values.Max(t => t.Completed);
                // Validate every output after stopping the timing; validation is not optional.
                foreach (var times in byName.Values)
                {
                    Assert.NotNull(times.FinalPath);
                    Assert.Equal(size, new FileInfo(times.FinalPath).Length);
                    await using var file = File.OpenRead(times.FinalPath);
                    Assert.Equal(expected, Convert.ToHexString(await SHA256.HashDataAsync(file)));
                    Assert.True(times.Resolving >= times.Submit);
                    Assert.True(times.FirstRead >= times.Submit);
                    Assert.True(times.Completed >= times.FirstRead);
                }
                Assert.Equal(jobs, Directory.GetFiles(Path.Combine(root, "files")).Length);
                double Ms(long a, long b) => Stopwatch.GetElapsedTime(a, b).TotalMilliseconds;
                output.WriteLine("BATCH " + JsonSerializer.Serialize(new
                {
                    run, pair, warmup = pair == 0, parallelism, coalescing, grouped,
                    combined = compareCombined && grouped,
                    flushes = compareGroups || compareCombined ? (int?)null : flushes,
                    groupTransactions = engine.Checkpoints?.GroupUsage.Groups ?? 0,
                    groupedRows = engine.Checkpoints?.GroupUsage.Rows ?? 0,
                    mib, cap, jobs, permittedJobs = 8, permittedConnections = compareCombined ? 4 : 1,
                    trace = Environment.GetEnvironmentVariable("VESPER_PHASE_TIMINGS") == "1",
                    elapsedMs = Ms(start, end), usefulBytes = (long)size * jobs,
                    requestCount = paths.Sum(server.Hits), hashVerified = true,
                    expectedSha256 = expected,
                    items = byId.Select(kv => new
                    {
                        id = kv.Key, addMs = Ms(kv.Value.Submit, kv.Value.Returned),
                        resolvingMs = Ms(kv.Value.Submit, kv.Value.Resolving),
                        firstReadMs = Ms(kv.Value.Submit, kv.Value.FirstRead),
                        completedMs = Ms(kv.Value.Submit, kv.Value.Completed),
                        // Lower bound only; fast connections can complete between progress samples.
                        sampledPeakConnections = kv.Value.SampledConnections
                    }).ToArray(),
                    rangeHeaders = server.RangeHeaders.Where(s => s.StartsWith($"/batch-{run}-", StringComparison.Ordinal)).ToArray()
                }));
            }
            finally
            {
                foreach (string path in paths) server.Extra.TryRemove(path, out _);
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
