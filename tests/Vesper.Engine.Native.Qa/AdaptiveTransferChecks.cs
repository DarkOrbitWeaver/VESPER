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
        Console.WriteLine($"peakServerResponses={server.Peak} requests={server.Requests} wireBodyBytes={server.Bytes}");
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
                        : (request.Contains("/large-", StringComparison.Ordinal) ? 64L : 16L) * MiB;
                    long start = 0, end = length - 1;
                    bool ranged = false;
                    while (await reader.ReadLineAsync(ct) is { Length: > 0 } header)
                    {
                        if (!header.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase)) continue;
                        string[] parts = header[13..].Split('-', 2);
                        if (!long.TryParse(parts[0], out start)) throw new InvalidDataException("Invalid range.");
                        if (parts.Length == 2 && parts[1].Length > 0) end = Math.Min(end, long.Parse(parts[1]));
                        if (start < 0 || start > end) throw new InvalidDataException("Invalid range bounds.");
                        ranged = true;
                    }
                    if (!_batch && !fast) await Task.Delay(shortPaced ? 150 : 80, ct);
                    string headers = $"HTTP/1.1 {(ranged ? "206 Partial Content" : "200 OK")}\r\n" +
                        $"Content-Length: {end - start + 1}\r\nContent-Type: application/octet-stream\r\n" +
                        "Accept-Ranges: bytes\r\nETag: \"adaptive-fixture\"\r\nConnection: close\r\n" +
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
                        await stream.WriteAsync(payload.AsMemory(from, size), ct);
                        Interlocked.Add(ref _bytes, size);
                        offset += size;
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
            finally { _stop.Dispose(); }
        }
    }
}
