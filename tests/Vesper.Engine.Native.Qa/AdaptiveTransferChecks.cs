using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Vesper.Engine;

internal static class AdaptiveTransferChecks
{
    private const int MiB = 1024 * 1024;
    private const long Length = 128L * MiB;
    private static readonly byte[] Block = MakeBlock();

    internal static async Task RunAsync(int limit, bool early = false, string workload = "long", bool bounded = false, bool buffered = false, bool setupDelay = false, bool combined = false, string? fixtureExecutable = null)
    {
        long length = workload == "long" ? Length : 32L * MiB;
        string expected = ExpectedHash(length);
        // Internal engineering profile only. Same native engine, same origin,
        // varying only its admission limit. Never contact an external server.
        // A new process is launched for each trial, keeping peak RAM comparable.
        {
            string root = Directory.CreateTempSubdirectory("vesper-adaptive-profile-").FullName;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                using var local = combined ? new Fixture(deadline.Token) : null;
                using var server = combined ? null : await FixtureProcess.StartAsync(deadline.Token, executable: fixtureExecutable);
                string url = local?.Url ?? server!.Url;
                string output = Path.Combine(root, "downloads");
                Directory.CreateDirectory(output);
                using var engine = DownloadEngine.Start(new EngineOptions
                {
                    DataDirectory = Path.Combine(root, "data"), DefaultFolder = output,
                    AllowPrivateNetworks = true, Proxy = ProxyMode.Direct,
                    MaxConnectionsPerJob = limit, MaxConnectionsPerHost = 24, EnableEarlyRangeRamp = early,
                    EnableBoundedRangeScheduler = bounded, EnableBufferedRangeWrites = buffered, EnableSetupDelayTailSplit = setupDelay
                });
                using var process = Process.GetCurrentProcess();
                process.Refresh();
                long initialPrivate = process.PrivateMemorySize64, initialWorkingSet = process.WorkingSet64;
                long peakPrivate = initialPrivate, peakWorkingSet = initialWorkingSet;
                TimeSpan initialCpu = process.TotalProcessorTime;
                var watch = Stopwatch.StartNew();
                var added = engine.Add(new AddRequest(new Uri(new Uri(url), $"/{workload}.bin").AbsoluteUri, FileName: "fixture.bin"));
                if (!added.Ok) throw new InvalidOperationException(added.Message);
                int peak = 0;
                JobSnapshot done;
                while (true)
                {
                    done = engine.Snapshot(added.JobId) ?? throw new InvalidOperationException("Missing job.");
                    peak = Math.Max(peak, done.Connections);
                    process.Refresh();
                    peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
                    peakWorkingSet = Math.Max(peakWorkingSet, process.WorkingSet64);
                    if (done.State == JobState.Completed) break;
                    if (JobStates.NeedsUser(done.State)) throw new InvalidOperationException($"{done.State}: {done.Message}");
                    await Task.Delay(25, deadline.Token);
                }
                watch.Stop();
                using var file = File.OpenRead(done.FinalPath!);
                if (file.Length != length || Convert.ToHexString(SHA256.HashData(file)) != expected)
                    throw new InvalidOperationException("Profile payload mismatch.");
                if (peak > limit || engine.HttpBuffers.ActiveBytes != 0 ||
                    engine.HttpBuffers.PeakActiveBytes > HttpTransferBuffers.DefaultMaxBytes || engine.HttpBuffers.CachedBytes > HttpTransferBuffers.IdleCachedBytes)
                    throw new InvalidOperationException("Transfer exceeded its resource budget.");
                process.Refresh();
                string stats = local is null ? await server!.StopAsync(deadline.Token) : await StopLocalAsync(local);
                Console.WriteLine($"ADAPTIVE limit={limit} early={early} workload={workload} bounded={bounded} buffered={buffered} setupDelay={setupDelay} combined={combined} elapsedMs={watch.Elapsed.TotalMilliseconds:F2} peakWorkers={peak} {stats} peakHttpArrays={engine.HttpBuffers.PeakActiveBytes} cachedHttpArrays={engine.HttpBuffers.CachedBytes} initialPrivate={initialPrivate} peakPrivate={peakPrivate} initialWorkingSet={initialWorkingSet} peakWorkingSet={peakWorkingSet} cpuMs={(process.TotalProcessorTime - initialCpu).TotalMilliseconds:F2} hashVerified=true");
            }
            finally { Directory.Delete(root, true); }
        }
    }

    private static async Task<string> StopLocalAsync(Fixture fixture)
    {
        await fixture.StopAsync();
        return $"peakServerResponses={fixture.Peak} requests={fixture.Requests} wireBodyBytes={fixture.Bytes}";
    }

    internal static async Task ServeFixtureAsync(bool batch = false)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var server = new Fixture(deadline.Token, batch);
        Console.WriteLine(server.Url);
        if (await Console.In.ReadLineAsync(deadline.Token) != "stop")
            throw new InvalidOperationException("Fixture owner did not request shutdown.");
        await server.StopAsync();
        Console.WriteLine($"peakServerResponses={server.Peak} requests={server.Requests} wireBodyBytes={server.Bytes} {server.BackoffStats}");
    }

    private sealed class FixtureProcess(Process process, string url, Task<string> errors) : IDisposable
    {
        internal string Url { get; } = url;

        internal static async Task<FixtureProcess> StartAsync(CancellationToken ct, bool batch = false, string? executable = null)
        {
            string exe = executable ?? Environment.ProcessPath ?? throw new InvalidOperationException("Native executable unavailable.");
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(batch ? "--serve-batch" : "--serve-adaptive");
            var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot launch fixture.");
            try
            {
                Task<string> errors = child.StandardError.ReadToEndAsync(ct);
                string url = await child.StandardOutput.ReadLineAsync(ct) ?? throw new IOException("Fixture failed to start.");
                if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || !address.IsLoopback)
                    throw new IOException("Fixture did not bind loopback.");
                return new FixtureProcess(child, url, errors);
            }
            catch
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(); }
                child.Dispose();
                throw;
            }
        }

        internal async Task<string> StopAsync(CancellationToken ct)
        {
            await process.StandardInput.WriteLineAsync("stop".AsMemory(), ct);
            await process.StandardInput.FlushAsync(ct);
            string stats = await process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            string stderr = await errors;
            if (process.ExitCode != 0 || !stats.StartsWith("peakServerResponses=", StringComparison.Ordinal))
                throw new IOException($"Fixture process exit {process.ExitCode}: {stderr}");
            return stats.Trim();
        }

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit();
                }
            }
            finally { process.Dispose(); }
        }
    }

    // Every block carries its absolute index, so a misplaced or repeated
    // aligned block cannot accidentally pass the expected digest.
    private static void StampBlock(byte[] buffer, long blockIndex)
        => System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buffer, blockIndex);

    private static string ExpectedHash(long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = (byte[])Block.Clone();
        for (long offset = 0; offset < length; offset += buffer.Length)
        {
            StampBlock(buffer, offset / buffer.Length);
            hash.AppendData(buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - offset)));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static byte[] MakeBlock()
    {
        byte[] value = new byte[64 * 1024];
        new Random(531).NextBytes(value);
        return value;
    }

    internal static async Task RunBatchAsync(bool grouped, bool small, bool large)
    {
        const int count = 20;
        long length = small ? MiB : (large ? 64L : 16L) * MiB;
        string expected = ExpectedHash(length);
        string root = Directory.CreateTempSubdirectory("vesper-native-batch-").FullName;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var fixture = await FixtureProcess.StartAsync(deadline.Token, batch: true);
            string output = Path.Combine(root, "downloads");
            Directory.CreateDirectory(output);
            var firstBody = new System.Collections.Concurrent.ConcurrentDictionary<Guid, long>();
            var options = new EngineOptions
            {
                DataDirectory = Path.Combine(root, "data"), DefaultFolder = output,
                AllowPrivateNetworks = true, Proxy = ProxyMode.Direct,
                MaxConnectionsPerJob = 1, MaxConnectionsPerHost = 8,
                MaxConcurrentJobs = small ? 1 : 8, MaxJobsPerHost = small ? 1 : 8,
                EnableGroupedCheckpoints = grouped,
                FirstBodyRead = (id, ticks) => firstBody.TryAdd(id, ticks)
            };
            using var process = Process.GetCurrentProcess();
            var ids = new List<Guid>(count);
            var first = new List<double>(count);
            var completion = new List<double>(count);
            long start = Stopwatch.GetTimestamp();
            long peakPrivate = 0, peakWs = 0;
            (long Groups, long Rows) usage;
            using (var engine = DownloadEngine.Start(options))
            {
                start = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++)
                {
                    long submitted = Stopwatch.GetTimestamp();
                    var added = engine.Add(new AddRequest(new Uri(new Uri(fixture.Url), $"/{(small ? "small" : large ? "large" : "batch")}-{i}.bin").AbsoluteUri,
                        FileName: $"fixture-{i}.bin"));
                    if (!added.Ok) throw new InvalidOperationException(added.Message);
                    ids.Add(added.JobId);
                    if (small)
                    {
                        await WaitAsync(added.JobId);
                        first.Add(Stopwatch.GetElapsedTime(submitted, firstBody[added.JobId]).TotalMilliseconds);
                        completion.Add(Stopwatch.GetElapsedTime(submitted).TotalMilliseconds);
                    }
                }
                if (!small) await Task.WhenAll(ids.Select(WaitAsync));
                double wall = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                usage = engine.Checkpoints?.GroupUsage ?? (0, 0);
                if (engine.HttpBuffers.ActiveBytes != 0 || engine.HttpBuffers.CachedBytes > HttpTransferBuffers.IdleCachedBytes)
                    throw new InvalidOperationException("HTTP buffers not released.");
                foreach (Guid id in ids)
                {
                    var job = engine.Snapshot(id)!;
                    using var file = File.OpenRead(job.FinalPath!);
                    if (file.Length != length || Convert.ToHexString(SHA256.HashData(file)) != expected)
                        throw new InvalidOperationException("Batch payload mismatch.");
                }
                string stats = await fixture.StopAsync(deadline.Token);
                double Median(List<double> a) { a.Sort(); return (a[9] + a[10]) / 2; }
                Console.WriteLine($"BATCH grouped={grouped} small={small} large={large} elapsedMs={wall:F2} firstBodyMedianMs={(small ? Median(first) : 0):F2} completionMedianMs={(small ? Median(completion) : 0):F2} groups={usage.Groups} groupedRows={usage.Rows} peakPrivate={peakPrivate} peakWorkingSet={peakWs} {stats} verified={count}");
                async Task WaitAsync(Guid id)
                {
                    while (true)
                    {
                        var job = engine.Snapshot(id) ?? throw new InvalidOperationException("Missing job.");
                        // All continuations use one process object only under its lock.
                        lock (process)
                        {
                            process.Refresh();
                            peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
                            peakWs = Math.Max(peakWs, process.WorkingSet64);
                        }
                        if (job.State == JobState.Completed) return;
                        if (JobStates.NeedsUser(job.State)) throw new InvalidOperationException($"{job.State}: {job.Message}");
                        await Task.Delay(5, deadline.Token);
                    }
                }
            }
            using (var reopened = DownloadEngine.Start(options))
                if (ids.Any(id => reopened.Snapshot(id)?.State != JobState.Completed))
                    throw new InvalidOperationException("Batch state was not durable after reopen.");
        }
        finally { Directory.Delete(root, true); }
    }

    // Frontier experiment: desktop-default scheduling and integrity checks.
    // The only experimental variable is the existing grouped-checkpoint flag.
    internal static async Task RunFrontierBatchAsync(string workload, bool grouped)
    {
        const int count = 6;
        const long length = 16L * MiB;
        string expected = ExpectedHash(length);
        string root = Directory.CreateTempSubdirectory("vesper-frontier-batch-").FullName;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var fixture = await FixtureProcess.StartAsync(deadline.Token, batch: true);
            string output = Path.Combine(root, "downloads");
            Directory.CreateDirectory(output);
            var firstBody = new System.Collections.Concurrent.ConcurrentDictionary<Guid, long>();
            var completed = new System.Collections.Concurrent.ConcurrentDictionary<Guid, long>();
            var options = new EngineOptions
            {
                DataDirectory = Path.Combine(root, "data"), DefaultFolder = output,
                AllowPrivateNetworks = true, Proxy = ProxyMode.Direct,
                MaxConnectionsPerJob = ConnectionAdvisor.AutomaticJobLimit(3),
                MaxConnectionsPerHost = ConnectionAdvisor.DesktopHostLimit,
                MaxConcurrentJobs = 3, MaxJobsPerHost = 2,
                EnableEarlyRangeRamp = true, EnableGroupedCheckpoints = grouped,
                FirstBodyRead = (id, ticks) => firstBody.TryAdd(id, ticks)
            };
            var ids = new List<Guid>(count);
            using var process = Process.GetCurrentProcess();
            using (var engine = DownloadEngine.Start(options))
            {
                engine.JobChanged += snapshot =>
                {
                    if (snapshot.State == JobState.Completed)
                        completed.TryAdd(snapshot.Id, Stopwatch.GetTimestamp());
                };
                process.Refresh();
                long peakPrivate = process.PrivateMemorySize64, peakWs = process.WorkingSet64;
                TimeSpan initialCpu = process.TotalProcessorTime;
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < count; i++)
                {
                    var added = engine.Add(new AddRequest(
                        new Uri(new Uri(fixture.Url), $"/frontier-{workload}-{i}.bin").AbsoluteUri,
                        FileName: $"fixture-{i}.bin", ExpectedSha256: expected));
                    if (!added.Ok) throw new InvalidOperationException(added.Message);
                    ids.Add(added.JobId);
                }

                int peakConnections = 0, peakJobs = 0, sharedSamples = 0, bothProgressSamples = 0;
                var previous = new Dictionary<Guid, long>();
                while (true)
                {
                    var jobs = ids.Select(id => engine.Snapshot(id) ?? throw new InvalidOperationException("Missing job.")).ToArray();
                    if (jobs.Any(j => JobStates.NeedsUser(j.State)))
                        throw new InvalidOperationException(string.Join("; ", jobs.Where(j => JobStates.NeedsUser(j.State)).Select(j => $"{j.State}: {j.Message}")));
                    if (jobs.All(j => j.State == JobState.Completed) && completed.Count == count) break;
                    var active = jobs.Where(j => j.Connections > 0).ToArray();
                    peakJobs = Math.Max(peakJobs, active.Length);
                    peakConnections = Math.Max(peakConnections, active.Sum(j => j.Connections));
                    if (active.Length == 2 && active.All(j => previous.ContainsKey(j.Id)))
                    {
                        sharedSamples++;
                        if (active.All(j => j.ProgressBytes > previous[j.Id])) bothProgressSamples++;
                    }
                    foreach (var j in jobs) previous[j.Id] = j.ProgressBytes;
                    process.Refresh();
                    peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
                    peakWs = Math.Max(peakWs, process.WorkingSet64);
                    await Task.Delay(25, deadline.Token);
                }
                double wall = Stopwatch.GetElapsedTime(start, completed.Values.Max()).TotalMilliseconds;
                double cpu = (process.TotalProcessorTime - initialCpu).TotalMilliseconds;
                if (peakJobs > options.MaxJobsPerHost || peakConnections > options.MaxConnectionsPerHost)
                    throw new InvalidOperationException("Sampled host limit exceeded.");
                if (engine.HttpBuffers.ActiveBytes != 0 || engine.HttpBuffers.CachedBytes > HttpTransferBuffers.IdleCachedBytes)
                    throw new InvalidOperationException("HTTP buffers not released.");
                foreach (Guid id in ids)
                {
                    var job = engine.Snapshot(id)!;
                    using var file = File.OpenRead(job.FinalPath!);
                    if (file.Length != length || !job.Sha256Verified || Convert.ToHexString(SHA256.HashData(file)) != expected)
                        throw new InvalidOperationException("Frontier batch hash mismatch.");
                }
                if (firstBody.Count != count || completed.Count != count)
                    throw new InvalidOperationException("Incomplete timing evidence.");
                var usage = engine.Checkpoints?.GroupUsage ?? (0L, 0L);
                string stats = await fixture.StopAsync(deadline.Token);
                double maxService = ids.Max(id => Stopwatch.GetElapsedTime(firstBody[id], completed[id]).TotalMilliseconds);
                Console.WriteLine($"FRONTIER workload={workload} grouped={grouped} elapsedMs={wall:F2} cpuMs={cpu:F2} peakPrivate={peakPrivate} peakWorkingSet={peakWs} peakJobs={peakJobs} peakConnections={peakConnections} sharedSamples={sharedSamples} bothProgressSamples={bothProgressSamples} maxBodyToCompleteMs={maxService:F2} groups={usage.Item1} groupedRows={usage.Item2} {stats} verified={count}");
            }
            using (var reopened = DownloadEngine.Start(options))
                if (ids.Any(id => reopened.Snapshot(id)?.State != JobState.Completed))
                    throw new InvalidOperationException("Frontier batch completion was not durable.");
        }
        finally { Directory.Delete(root, true); }
    }

    // Late-arriving same-origin workload: compare the desktop's automatic
    // ceiling to a conservative cap. Both retain adaptive ramp and hard limits.
    internal static async Task RunFrontierFairnessAsync(bool conservative, bool bottleneck = false, bool backoff = false)
    {
        const long firstLength = 64L * MiB, secondLength = 16L * MiB;
        string firstHash = ExpectedHash(firstLength), secondHash = ExpectedHash(secondLength);
        string root = Directory.CreateTempSubdirectory("vesper-frontier-fairness-").FullName;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            using var fixture = await FixtureProcess.StartAsync(deadline.Token, batch: true);
            string output = Path.Combine(root, "downloads");
            Directory.CreateDirectory(output);
            var firstBody = new System.Collections.Concurrent.ConcurrentDictionary<Guid, long>();
            var completed = new System.Collections.Concurrent.ConcurrentDictionary<Guid, long>();
            var options = new EngineOptions
            {
                DataDirectory = Path.Combine(root, "data"), DefaultFolder = output,
                AllowPrivateNetworks = true, Proxy = ProxyMode.Direct,
                MaxConnectionsPerJob = conservative ? 4 : ConnectionAdvisor.AutomaticJobLimit(3),
                MaxConnectionsPerHost = ConnectionAdvisor.DesktopHostLimit,
                MaxConcurrentJobs = 3, MaxJobsPerHost = 2, EnableEarlyRangeRamp = true,
                FirstBodyRead = (id, ticks) => firstBody.TryAdd(id, ticks)
            };
            using var process = Process.GetCurrentProcess();
            using (var engine = DownloadEngine.Start(options))
            {
                engine.JobChanged += job =>
                {
                    if (job.State == JobState.Completed)
                        completed.TryAdd(job.Id, Stopwatch.GetTimestamp());
                };
                process.Refresh();
                long peakPrivate = process.PrivateMemorySize64, peakWs = process.WorkingSet64;
                TimeSpan initialCpu = process.TotalProcessorTime;
                long start = Stopwatch.GetTimestamp();
                Guid Add(string route, string name, string digest)
                {
                    var result = engine.Add(new AddRequest(new Uri(new Uri(fixture.Url), route).AbsoluteUri,
                        FileName: name, ExpectedSha256: digest));
                    if (!result.Ok) throw new InvalidOperationException(result.Message);
                    return result.JobId;
                }
                string route = backoff ? "backoff" : bottleneck ? "shared" : "paced";
                Guid first = Add($"/frontier-{route}-large-0.bin", "first.bin", firstHash);
                // Fixed arrival time, not a worker-count-dependent trigger:
                // admission is identical across configurations.
                await Task.Delay(1000, deadline.Token);
                var beforeSecond = engine.Snapshot(first) ?? throw new InvalidOperationException("Missing first job.");
                long secondSubmitted = Stopwatch.GetTimestamp();
                Guid second = Add($"/frontier-{route}-1.bin", "second.bin", secondHash);
                int peakFirst = beforeSecond.Connections, peakSecond = 0, peakTotal = peakFirst;
                int shared = 0, bothProgress = 0;
                long previousA = beforeSecond.ProgressBytes, previousB = 0;
                long sharedBytesA = 0, sharedBytesB = 0;
                bool wasShared = false;
                while (true)
                {
                    var a = engine.Snapshot(first) ?? throw new InvalidOperationException("Missing first job.");
                    var b = engine.Snapshot(second) ?? throw new InvalidOperationException("Missing second job.");
                    if (JobStates.NeedsUser(a.State) || JobStates.NeedsUser(b.State))
                        throw new InvalidOperationException($"{a.State}: {a.Message}; {b.State}: {b.Message}");
                    if (a.State == JobState.Completed && b.State == JobState.Completed && completed.Count == 2) break;
                    peakFirst = Math.Max(peakFirst, a.Connections);
                    peakSecond = Math.Max(peakSecond, b.Connections);
                    peakTotal = Math.Max(peakTotal, a.Connections + b.Connections);
                    bool isShared = a.Connections > 0 && b.Connections > 0
                        && firstBody.ContainsKey(first) && firstBody.ContainsKey(second);
                    if (isShared && wasShared)
                    {
                        long deltaA = Math.Max(0, a.ProgressBytes - previousA);
                        long deltaB = Math.Max(0, b.ProgressBytes - previousB);
                        shared++;
                        if (deltaA > 0 && deltaB > 0) bothProgress++;
                        sharedBytesA += deltaA; sharedBytesB += deltaB;
                    }
                    previousA = a.ProgressBytes; previousB = b.ProgressBytes; wasShared = isShared;
                    process.Refresh();
                    peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
                    peakWs = Math.Max(peakWs, process.WorkingSet64);
                    await Task.Delay(50, deadline.Token);
                }
                double wall = Stopwatch.GetElapsedTime(start, completed.Values.Max()).TotalMilliseconds;
                double cpu = (process.TotalProcessorTime - initialCpu).TotalMilliseconds;
                if (peakTotal > options.MaxConnectionsPerHost || peakFirst > options.MaxConnectionsPerJob
                    || peakSecond > options.MaxConnectionsPerJob)
                    throw new InvalidOperationException("Sampled connection ceiling exceeded.");
                if (engine.HttpBuffers.ActiveBytes != 0 || engine.HttpBuffers.CachedBytes > HttpTransferBuffers.IdleCachedBytes)
                    throw new InvalidOperationException("HTTP buffers not released.");
                foreach (var (id, length, digest) in new[] { (first, firstLength, firstHash), (second, secondLength, secondHash) })
                {
                    var job = engine.Snapshot(id)!;
                    using var file = File.OpenRead(job.FinalPath!);
                    if (file.Length != length || !job.Sha256Verified || Convert.ToHexString(SHA256.HashData(file)) != digest)
                        throw new InvalidOperationException("Fairness fixture hash mismatch.");
                }
                string stats = await fixture.StopAsync(deadline.Token);
                if (backoff && (!stats.Contains("throttles=1 ", StringComparison.Ordinal) || !stats.Contains("retryFloorVerified=True", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Expected a verified server Retry-After recovery: " + stats);
                Console.WriteLine($"FAIRNESS workload={route} conservative={conservative} limit={options.MaxConnectionsPerJob} elapsedMs={wall:F2} cpuMs={cpu:F2} arrivalMs={Stopwatch.GetElapsedTime(start, secondSubmitted).TotalMilliseconds:F2} beforeSecondConnections={beforeSecond.Connections} beforeSecondBytes={beforeSecond.ProgressBytes} lateFirstBodyMs={Stopwatch.GetElapsedTime(secondSubmitted, firstBody[second]).TotalMilliseconds:F2} lateCompleteMs={Stopwatch.GetElapsedTime(secondSubmitted, completed[second]).TotalMilliseconds:F2} peakFirst={peakFirst} peakSecond={peakSecond} peakTotal={peakTotal} sharedSamples={shared} bothProgressSamples={bothProgress} sharedBytesFirst={sharedBytesA} sharedBytesSecond={sharedBytesB} peakPrivate={peakPrivate} peakWorkingSet={peakWs} {stats} verified=2");
            }
            using var reopened = DownloadEngine.Start(options);
            if (reopened.Snapshots().Count != 2 || reopened.Snapshots().Any(j => j.State != JobState.Completed || !j.Sha256Verified))
                throw new InvalidOperationException("Fairness completion not durable.");
        }
        finally { Directory.Delete(root, true); }
    }

    // Keep the same native process alive through many engine/fixture lifetimes.
    // Do not force GC: retain the observed process high-water and idle behavior.
    internal static async Task StressSoakAsync(int rounds)
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        long baseline = process.PrivateMemorySize64;
        int handles = process.HandleCount;
        Console.WriteLine($"SOAK start rounds={rounds} private={baseline} handles={handles}");
        for (int i = 0; i < rounds; i++)
        {
            Console.WriteLine($"SOAK begin round={i + 1} buffered={i % 2 != 0}");
            await StressCancellationAsync(buffered: i % 2 != 0, combined: true);
            await Task.Delay(250);
            process.Refresh();
            Console.WriteLine($"SOAK round={i + 1} private={process.PrivateMemorySize64} workingSet={process.WorkingSet64} handles={process.HandleCount} threads={process.Threads.Count}");
        }
        await Task.Delay(TimeSpan.FromSeconds(5));
        process.Refresh();
        Console.WriteLine($"SOAK complete rounds={rounds} transitions={rounds * 8} verified=true private={process.PrivateMemorySize64} workingSet={process.WorkingSet64} handles={process.HandleCount}");
    }

    internal static async Task StressCancellationAsync(bool buffered, bool combined = false)
    {
        string root = Directory.CreateTempSubdirectory("vesper-native-lifetime-").FullName;
        bool released = true;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(110));
            using var local = combined ? new Fixture(deadline.Token) : null;
            using var fixture = combined ? null : await FixtureProcess.StartAsync(deadline.Token);
            string url = local?.Url ?? fixture!.Url;
            var options = new EngineOptions
            {
                DataDirectory = Path.Combine(root, "data"), DefaultFolder = Path.Combine(root, "downloads"),
                AllowPrivateNetworks = true, Proxy = ProxyMode.Direct,
                MaxConnectionsPerJob = 16, MaxConnectionsPerHost = 24, EnableEarlyRangeRamp = true,
                EnableBoundedRangeScheduler = buffered, EnableBufferedRangeWrites = buffered
            };
            Directory.CreateDirectory(options.DefaultFolder);
            DownloadEngine engine = DownloadEngine.Start(options);
            released = false;
            bool primaryFailed = false;
            string phase = "add";
            Func<string>? describeDrain = null;
            async Task ReleaseAsync()
            {
                Console.WriteLine($"LIFETIME releasing phase={phase}");
                Task completion = engine.DisposeAndGetCompletion(TimeSpan.Zero, observeDrain: inspect => describeDrain = inspect);
                try { await completion.WaitAsync(TimeSpan.FromSeconds(25)); }
                catch
                {
                    Console.Error.WriteLine($"LIFETIME release failed phase={phase} task={completion.Status} {describeDrain?.Invoke()}");
                    throw;
                }
                released = true;
                describeDrain = null;
            }
            try
            {
                var added = engine.Add(new AddRequest(url, FileName: "lifetime.bin"));
                if (!added.Ok) throw new InvalidOperationException(added.Message);
                Guid id = added.JobId;
                long committed = 0;
                for (int i = 0; i < 8; i++)
                {
                    phase = $"cycle-{i + 1}-active";
                    var active = await WaitAsync(s => s.State == JobState.Downloading && s.ProgressBytes >= committed + 256 * 1024
                        && s.Connections >= 2);
                    if (i % 2 == 0)
                    {
                        engine.Pause(id);
                        phase = $"cycle-{i + 1}-paused";
                        var paused = await WaitAsync(s => s.State == JobState.Paused);
                        if (paused.CommittedBytes <= committed || engine.HttpBuffers.ActiveBytes != 0)
                            throw new InvalidOperationException("Pause lost progress or retained a transfer lease.");
                        committed = paused.CommittedBytes;
                        engine.Resume(id);
                    }
                    else
                    {
                        phase = $"cycle-{i + 1}-reopen";
                        await ReleaseAsync();
                        if (engine.HttpBuffers.ActiveBytes != 0)
                            throw new InvalidOperationException("Engine disposal retained a transfer lease.");
                        engine = DownloadEngine.Start(options);
                        released = false;
                        var recovered = engine.Snapshot(id) ?? throw new InvalidOperationException("Missing recovered job.");
                        if (recovered.CommittedBytes <= committed)
                            throw new InvalidOperationException("Engine reopen lost committed progress.");
                        committed = recovered.CommittedBytes;
                    }
                    Console.WriteLine($"LIFETIME cycle={i + 1} activeWorkers={active.Connections} committed={committed}");
                }
                phase = "final-transfer";
                var done = await WaitAsync(s => s.State == JobState.Completed);
                string expected = ExpectedHash(Length);
                using var file = File.OpenRead(done.FinalPath!);
                if (file.Length != Length || Convert.ToHexString(SHA256.HashData(file)) != expected)
                    throw new InvalidOperationException("Cancellation stress payload mismatch.");
                if (engine.HttpBuffers.ActiveBytes != 0 || engine.HttpBuffers.CachedBytes > HttpTransferBuffers.IdleCachedBytes)
                    throw new InvalidOperationException("Final transfer leases retained.");
                phase = "fixture-stop";
                string stats = local is null ? await fixture!.StopAsync(deadline.Token) : await StopLocalAsync(local);
                Console.WriteLine($"LIFETIME verified=true buffered={buffered} combined={combined} pauses=4 reopens=4 {stats}");

                async Task<JobSnapshot> WaitAsync(Func<JobSnapshot, bool> condition)
                {
                    long lastReport = Stopwatch.GetTimestamp();
                    while (true)
                    {
                        var job = engine.Snapshot(id) ?? throw new InvalidOperationException("Missing job.");
                        if (condition(job)) return job;
                        if (job.State == JobState.Completed || JobStates.NeedsUser(job.State) && job.State != JobState.Paused)
                            throw new InvalidOperationException($"{job.State}: {job.Message}");
                        if (Stopwatch.GetElapsedTime(lastReport) >= TimeSpan.FromSeconds(5))
                        {
                            lastReport = Stopwatch.GetTimestamp();
                            Console.WriteLine($"LIFETIME waiting phase={phase} state={job.State} progress={job.ProgressBytes} committed={job.CommittedBytes} workers={job.Connections} activeArrays={engine.HttpBuffers.ActiveBytes} fixtureRequests={local?.Requests} fixtureBytes={local?.Bytes} poolThreads={ThreadPool.ThreadCount} pending={ThreadPool.PendingWorkItemCount} completed={ThreadPool.CompletedWorkItemCount}");
                        }
                        await Task.Delay(20, deadline.Token);
                    }
                }
            }
            catch (Exception ex)
            {
                primaryFailed = true;
                Console.Error.WriteLine($"LIFETIME primary failure phase={phase}: {ex}");
                throw;
            }
            finally
            {
                try { if (!released) await ReleaseAsync(); }
                catch when (primaryFailed) { /* preserve original failure; release diagnostics are above */ }
            }
        }
        finally
        {
            if (released) Directory.Delete(root, true);
            else Console.Error.WriteLine("LIFETIME release unverified; retaining fixture directory for investigation.");
        }
    }
    private sealed class Fixture : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop;
        private readonly Task _loop;
        private readonly bool _batch;
        private int _active, _peak, _requests;
        private long _bytes;
        private readonly SemaphoreSlim _sharedLink = new(1, 1);
        private readonly long _created = Stopwatch.GetTimestamp();
        private long _throttledAt, _retriedAt;
        private int _throttles;
        internal string BackoffStats
        {
            get
            {
                long start = Interlocked.Read(ref _throttledAt), end = Interlocked.Read(ref _retriedAt);
                double delay = start > 0 && end >= start ? Stopwatch.GetElapsedTime(start, end).TotalMilliseconds : 0;
                return $"throttles={_throttles} retryDelayMs={delay:F2} retryFloorVerified={delay >= 950}";
            }
        }
        internal int Peak => Volatile.Read(ref _peak);
        internal int Requests => Volatile.Read(ref _requests);
        internal long Bytes => Interlocked.Read(ref _bytes);
        internal string Url { get; }

        internal Fixture(CancellationToken ct, bool batch = false)
        {
            _batch = batch;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/file.bin";
            _loop = ServeAsync();
        }

        private async Task ServeAsync()
        {
            var pending = new List<Task>();
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    pending.RemoveAll(t => t.IsCompletedSuccessfully);
                    pending.Add(ReplyAsync(client, _stop.Token));
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (SocketException) when (_stop.IsCancellationRequested) { }
            finally { await Task.WhenAll(pending); }
        }

        private async Task ReplyAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                int active = Interlocked.Increment(ref _active);
                int previous;
                while (active > (previous = Volatile.Read(ref _peak)) &&
                    Interlocked.CompareExchange(ref _peak, active, previous) != previous) { }
                Interlocked.Increment(ref _requests);
                try
                {
                    client.NoDelay = true;
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                    string? request = await reader.ReadLineAsync(ct);
                    if (request is null) return;
                    bool shortPaced = !_batch && request.Contains("/short.bin", StringComparison.Ordinal);
                    bool fast = !_batch && request.Contains("/fast.bin", StringComparison.Ordinal);
                    long length = !_batch ? (shortPaced || fast ? 32L * MiB : Length)
                        : request.Contains("/small-", StringComparison.Ordinal) ? MiB
                        : (request.Contains("/large-", StringComparison.Ordinal) || (request.Contains("/frontier-", StringComparison.Ordinal) && request.Contains("-large-", StringComparison.Ordinal)) ? 64L : 16L) * MiB;
                    long start = 0, end = length - 1;
                    bool ranged = false;
                    bool frontierShared = _batch && (request.Contains("/frontier-shared-", StringComparison.Ordinal) || request.Contains("/frontier-backoff-", StringComparison.Ordinal));
                    bool frontierPaced = _batch && request.Contains("/frontier-paced-", StringComparison.Ordinal);
                    bool rejectOnce = _batch && request.Contains("/frontier-backoff-1.bin", StringComparison.Ordinal);
                    bool frontierNoRange = _batch && request.Contains("/frontier-norange-", StringComparison.Ordinal);
                    while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
                    {
                        if (!header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase)) continue;
                        string[] parts = header[13..].Split('-', 2);
                        if (!long.TryParse(parts[0], out start)) throw new InvalidDataException("Invalid range.");
                        if (parts.Length == 2 && parts[1].Length > 0) end = Math.Min(end, long.Parse(parts[1]));
                        if (start < 0 || start > end) throw new InvalidDataException("Invalid range bounds.");
                        ranged = true;
                    }
                    if (frontierNoRange) { start = 0; end = length - 1; ranged = false; }
                    if (rejectOnce)
                    {
                        long now = Stopwatch.GetTimestamp();
                        if (Interlocked.CompareExchange(ref _throttledAt, now, 0) == 0)
                        {
                            Interlocked.Increment(ref _throttles);
                            await stream.WriteAsync("HTTP/1.1 429 Too Many Requests\r\nRetry-After: 1\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                            return;
                        }
                        Interlocked.CompareExchange(ref _retriedAt, now, 0);
                    }
                    if (frontierPaced || frontierShared) await Task.Delay(60, ct);
                    if (!_batch && !fast) await Task.Delay(shortPaced ? 150 : 80, ct);
                    string headers = $"HTTP/1.1 {(ranged ? "206 Partial Content" : "200 OK")}\r\n" +
                        $"Content-Length: {end - start + 1}\r\nContent-Type: application/octet-stream\r\n" +
                        (frontierNoRange ? "Accept-Ranges: none\r\n" : "Accept-Ranges: bytes\r\n") +
                        "ETag: \"adaptive-fixture\"\r\nConnection: close\r\n" +
                        (ranged ? $"Content-Range: bytes {start}-{end}/{length}\r\n" : "") + "\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
                    if (request.StartsWith("HEAD ", StringComparison.Ordinal)) return;
                    byte[] payload = (byte[])Block.Clone();
                    long stamped = -1;
                    for (long offset = start; offset <= end;)
                    {
                        long blockIndex = offset / Block.Length;
                        if (stamped != blockIndex)
                        {
                            StampBlock(payload, blockIndex);
                            stamped = blockIndex;
                        }
                        int from = (int)(offset % Block.Length);
                        int size = (int)Math.Min(end - offset + 1, Math.Min(_batch || fast ? Block.Length : 16 * 1024, Block.Length - from));
                        if (frontierShared)
                        {
                            // One shared serialized link across every response. Change the
                            // nominal service rate every two seconds; actual rate depends
                            // on scheduling and loopback writes. No per-worker rate bonus.
                            await _sharedLink.WaitAsync(ct);
                            try
                            {
                                int delay = ((int)(Stopwatch.GetElapsedTime(_created).TotalSeconds / 2) % 2 == 0) ? 4 : 16;
                                await Task.Delay(delay, ct);
                                await stream.WriteAsync(payload.AsMemory(from, size), ct);
                            }
                            finally { _sharedLink.Release(); }
                        }
                        else await stream.WriteAsync(payload.AsMemory(from, size), ct);
                        Interlocked.Add(ref _bytes, size);
                        offset += size;
                        if (frontierPaced) await Task.Delay(5, ct);
                        if (!_batch && !fast) await Task.Delay(8, ct);
                    }
                }
                catch (IOException) { /* expected when a worker retires an open range */ }
                catch (SocketException) { }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                finally { Interlocked.Decrement(ref _active); }
            }
        }

        internal async Task StopAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            await _loop;
        }

        public void Dispose()
        {
            try { StopAsync().GetAwaiter().GetResult(); }
            finally { _sharedLink.Dispose(); _stop.Dispose(); }
        }
    }
}
