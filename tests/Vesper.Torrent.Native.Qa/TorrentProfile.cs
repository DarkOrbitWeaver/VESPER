using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MonoTorrent;
using MonoTorrent.Client;

// Independent loopback origin, fresh native downloader process per trial.
// No public peer discovery, registry changes, or normal application state.
internal static class TorrentProfile
{
    internal static async Task<int> RunAsync(int cacheMiB)
    {
        if (cacheMiB is not (1 or 4 or 16)) throw new ArgumentOutOfRangeException(nameof(cacheMiB));
        string root = Directory.CreateTempSubdirectory("vesper-torrent-profile-").FullName;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            string source = Path.Combine(root, "fixture.bin");
            byte[] block = new byte[64 * 1024];
            var random = new Random(531);
            using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = File.Create(source))
            {
                for (int i = 0; i < 1024; i++)
                {
                    random.NextBytes(block);
                    expected.AppendData(block);
                    await file.WriteAsync(block, deadline.Token);
                }
            }
            byte[] digest = expected.GetHashAndReset();
            string metadata = Path.Combine(root, "fixture.torrent");
            await new TorrentCreator().CreateAsync(new TorrentFileSource(source), metadata);
            var torrent = Torrent.Load(File.ReadAllBytes(metadata));

            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("--serve-profile");
            start.ArgumentList.Add(root);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Seeder launch failed.");
            try
            {
                var errors = child.StandardError.ReadToEndAsync(deadline.Token);
                string? ready = await child.StandardOutput.ReadLineAsync(deadline.Token);
                if (!int.TryParse(ready, out int port) || port is < 1 or > 65535)
                    throw new InvalidOperationException("Seeder failed to start.");
                using var process = Process.GetCurrentProcess();
                process.Refresh();
                long baselinePrivate = process.PrivateMemorySize64, baselineWs = process.WorkingSet64;
                long peakPrivate = baselinePrivate, peakWs = baselineWs;
                TimeSpan initialCpu = process.TotalProcessorTime;
                var clock = Stopwatch.StartNew();
                double elapsed;
                using (var client = LocalClient(root, "download-cache", 0, cacheMiB))
                {
                    var job = await client.AddAsync(torrent, Path.Combine(root, "download"), Settings());
                    await job.StartAsync();
                    await job.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{port}")));
                    while (job.State != TorrentState.Seeding || !job.Files.Single().BitField.AllTrue)
                    {
                        if (job.State == TorrentState.Error) throw new InvalidOperationException("Torrent error.");
                        Sample();
                        await Task.Delay(10, deadline.Token);
                    }
                    await job.StopAsync();
                    elapsed = clock.Elapsed.TotalMilliseconds;
                    Sample();
                    using var file = File.OpenRead(job.Files.Single().FullPath);
                    if (file.Length != 64L * 1024 * 1024 ||
                        !SHA256.HashData(file).AsSpan().SequenceEqual(digest))
                        throw new InvalidDataException("Profile payload mismatch.");
                    await client.RemoveAsync(job);
                }
                process.Refresh();
                long releasedPrivate = process.PrivateMemorySize64;
                await child.StandardInput.WriteLineAsync("done");
                await child.WaitForExitAsync(deadline.Token);
                if (child.ExitCode != 0) throw new IOException(await errors);
                Console.WriteLine($"TORRENT cacheMiB={cacheMiB} elapsedMs={elapsed:F2} baselinePrivate={baselinePrivate} peakPrivate={peakPrivate} baselineWorkingSet={baselineWs} peakWorkingSet={peakWs} releasedPrivate={releasedPrivate} cpuMs={(process.TotalProcessorTime - initialCpu).TotalMilliseconds:F2} verified=true");
                return 0;

                void Sample()
                {
                    process.Refresh();
                    peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
                    peakWs = Math.Max(peakWs, process.WorkingSet64);
                }
            }
            finally
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
            }
        }
        finally { Directory.Delete(root, true); }
    }

    internal static async Task<int> ServeAsync(string root)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!string.Equals(Path.GetDirectoryName(root), Path.TrimEndingDirectorySeparator(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(root).StartsWith("vesper-torrent-profile-", StringComparison.Ordinal) ||
            (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Expected private fixture root.");
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        using var client = LocalClient(root, "seed-cache", port, 4);
        var torrent = Torrent.Load(File.ReadAllBytes(Path.Combine(root, "fixture.torrent")));
        var seed = await client.AddAsync(torrent, Path.Combine(root, "seed"), Settings());
        string path = seed.Files.Single().FullPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Path.Combine(root, "fixture.bin"), path);
        await seed.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        while (seed.State != TorrentState.Seeding) await Task.Delay(20, deadline.Token);
        Console.WriteLine(port);
        if (await Console.In.ReadLineAsync(deadline.Token) != "done")
            throw new IOException("Fixture owner disconnected.");
        await seed.StopAsync();
        return 0;
    }

    private static TorrentSettings Settings() => new TorrentSettingsBuilder
        { AllowDht = false, AllowPeerExchange = false }.ToSettings();

    private static ClientEngine LocalClient(string root, string cache, int port, int cacheMiB)
    {
        var builder = new EngineSettingsBuilder
        {
            CacheDirectory = Path.Combine(root, cache), AllowPortForwarding = false,
            AllowLocalPeerDiscovery = false, AutoSaveLoadDhtCache = false,
            AutoSaveLoadFastResume = true, FastResumeMode = FastResumeMode.Accurate,
            DhtEndPoint = null, UsePartialFiles = true,
            MaximumConnections = 80, MaximumOpenFiles = 32, DiskCacheBytes = cacheMiB * 1024 * 1024
        };
        builder.ListenEndPoints.Clear();
        builder.ListenEndPoints.Add("ipv4", new IPEndPoint(IPAddress.Loopback, port));
        return new ClientEngine(builder.ToSettings());
    }
}
