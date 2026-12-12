using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MonoTorrent;
using MonoTorrent.Client;

// QA only: no production registry, firewall changes, public trackers or DHT.
// Prove that the pinned peer library can be compiled and actually transfer
// bytes locally. This is not a proposed separate production process.
if (args is ["--profile", string capacity] && int.TryParse(capacity, out int cacheMiB))
    return await TorrentProfile.RunAsync(cacheMiB);
if (args is ["--serve-profile", string fixtureRoot])
    return await TorrentProfile.ServeAsync(fixtureRoot);
if (args.Length != 0) throw new ArgumentException("Unknown torrent QA mode.");

string root = Directory.CreateTempSubdirectory("vesper-native-torrent-").FullName;
try
{
    var source = Path.Combine(root, "fixture.bin");
    byte[] expected = new byte[1024 * 1024];
    new Random(17).NextBytes(expected);
    File.WriteAllBytes(source, expected);
    string metadata = Path.Combine(root, "fixture.torrent");
    await new TorrentCreator().CreateAsync(new TorrentFileSource(source), metadata);
    var torrent = Torrent.Load(File.ReadAllBytes(metadata));

    int port;
    using (var socket = new TcpListener(IPAddress.Loopback, 0))
    {
        socket.Start();
        port = ((IPEndPoint)socket.LocalEndpoint).Port;
    }
    using var seeder = LocalClient("seed-cache", port);
    using var downloader = LocalClient("download-cache", 0);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    var settings = new TorrentSettingsBuilder { AllowDht = false, AllowPeerExchange = false }.ToSettings();
    var seed = await seeder.AddAsync(torrent, Path.Combine(root, "seed"), settings);
    string seedPath = seed.Files.Single().FullPath;
    Directory.CreateDirectory(Path.GetDirectoryName(seedPath)!);
    File.Copy(source, seedPath);
    await seed.StartAsync();
    await Wait(() => seed.State == TorrentState.Seeding, deadline.Token);

    var job = await downloader.AddAsync(torrent, Path.Combine(root, "download"), settings);
    await job.StartAsync();
    await job.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{port}")));
    await Wait(() => job.State == TorrentState.Seeding && job.Files.Single().BitField.AllTrue, deadline.Token);
    await job.StopAsync();
    byte[] actual = File.ReadAllBytes(job.Files.Single().FullPath);
    if (!actual.AsSpan().SequenceEqual(expected))
        throw new InvalidDataException("Local native transfer bytes differ.");
    Console.WriteLine("Exact local transfer SHA256: " + Convert.ToHexString(SHA256.HashData(actual)));
    await downloader.RemoveAsync(job);

    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
    var missing = MagnetLink.Parse("magnet:?xt=urn:btih:0123456789012345678901234567890123456789");
    var pending = downloader.DownloadMetadataAsync(missing, cancellation.Token);
    await Wait(() => downloader.Contains(missing.InfoHashes), deadline.Token);
    cancellation.Cancel();
    try { await pending.WaitAsync(deadline.Token); throw new InvalidOperationException("Canceled lookup completed."); }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested && !deadline.IsCancellationRequested) { }
    if (downloader.Contains(missing.InfoHashes)) throw new InvalidOperationException("Metadata manager remained registered.");
    await seed.StopAsync();
    Console.WriteLine("Local peer transfer, integrity and metadata cancellation passed.");
    return 0;

    ClientEngine LocalClient(string cache, int listenPort)
    {
        var builder = new EngineSettingsBuilder
        {
            CacheDirectory = Path.Combine(root, cache), AllowPortForwarding = false,
            AllowLocalPeerDiscovery = false, AutoSaveLoadDhtCache = false,
            DhtEndPoint = null, UsePartialFiles = true
        };
        builder.ListenEndPoints.Clear();
        builder.ListenEndPoints.Add("ipv4", new IPEndPoint(IPAddress.Loopback, listenPort));
        return new ClientEngine(builder.ToSettings());
    }
}
finally { Directory.Delete(root, true); }

static async Task Wait(Func<bool> condition, CancellationToken ct)
{
    while (!condition()) await Task.Delay(30, ct);
}
