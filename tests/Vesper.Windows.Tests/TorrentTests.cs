using System.Net;
using System.Net.Sockets;
using System.Text;
using MonoTorrent;
using MonoTorrent.Client;
using Vesper.Engine;
using VESPER;

namespace Vesper.Windows.Tests;

public sealed class TorrentTests
{
    private static ClientEngine Loopback(string cache, int port = 0)
    {
        var settings = new EngineSettingsBuilder
        {
            CacheDirectory = cache, AllowPortForwarding = false, AllowLocalPeerDiscovery = false,
            AutoSaveLoadDhtCache = false, AutoSaveLoadFastResume = true, FastResumeMode = FastResumeMode.Accurate,
            DhtEndPoint = null, UsePartialFiles = true
        };
        settings.ListenEndPoints.Clear();
        settings.ListenEndPoints.Add("ipv4", new IPEndPoint(IPAddress.Loopback, port));
        return new ClientEngine(settings.ToSettings());
    }
    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
    private static async Task Wait(Func<bool> condition, CancellationToken ct)
    {
        while (!condition()) await Task.Delay(30, ct);
    }

    [Fact]
    public async Task Magnet_lookup_does_not_block_controls_and_shutdown_cancels_it()
    {
        string root = Path.Combine(Path.GetTempPath(), "vesper-magnet-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var clientCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new TorrentTransfers(root, true, 0, createClient: () =>
        {
            var client = Loopback(Path.Combine(root, "cache"));
            clientCreated.TrySetResult();
            return client;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<byte[]>? lookup = null;
        try
        {
            lookup = service.ResolveMagnetAsync("magnet:?xt=urn:btih:0123456789012345678901234567890123456789", timeout.Token);
            await clientCreated.Task.WaitAsync(timeout.Token);
            await service.RestoreAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(lookup.IsCompleted);
            await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await lookup);
        }
        finally
        {
            timeout.Cancel();
            if (lookup is not null) { try { await lookup; } catch (OperationCanceledException) { } }
            await service.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Native_torrents_select_verify_stop_restore_and_resume_files()
    {
        string root = Path.Combine(Path.GetTempPath(), "vesper-torrent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string source = Path.Combine(root, "source");
            Directory.CreateDirectory(source);
            byte[] a = new byte[1024*1024], b = new byte[1024*1024];
            new Random(17).NextBytes(a); new Random(18).NextBytes(b);
            File.WriteAllBytes(Path.Combine(source, "a.bin"), a);
            File.WriteAllBytes(Path.Combine(source, "b.bin"), b);
            string path = Path.Combine(root, "fixture.torrent");
            await new TorrentCreator().CreateAsync(new TorrentFileSource(source), path);
            byte[] metadata = File.ReadAllBytes(path);
            var torrent = Torrent.Load(metadata);
            TorrentTransfers.ValidateMetadata(torrent);
            int port = FreePort();
            using var seed = Loopback(Path.Combine(root, "seed-cache"), port);
            var manager = await seed.AddAsync(torrent, Path.Combine(root, "seed"),
                new TorrentSettingsBuilder { AllowDht = false, AllowPeerExchange = false }.ToSettings());
            foreach (var file in manager.Files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file.FullPath)!);
                File.Copy(Path.Combine(source, Path.GetFileName(file.Path)), file.FullPath);
            }
            await manager.StartAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            await Wait(() => manager.State == TorrentState.Seeding, timeout.Token);

            string data = Path.Combine(root, "data"), output = Path.Combine(root, "output");
            Directory.CreateDirectory(output);
            ClientEngine? download = null;
            TorrentTransfers NewService() => new(data, true, 0, createClient: () => download = Loopback(Path.Combine(data, "cache")));
            var selection = torrent.Files.ToDictionary(f => f.Path,
                f => Path.GetFileName(f.Path) == "a.bin" ? Priority.High : Priority.DoNotDownload);
            Guid id;
            string firstPath, secondPath;
            await using (var service = NewService())
            {
                // Metadata-only acquisition must use an ordinary local tracker, not
                // download payload before the user makes a selection.
                var tracker = new TcpListener(IPAddress.Loopback, 0);
                tracker.Start();
                int trackerPort = ((IPEndPoint)tracker.LocalEndpoint).Port;
                using var trackerStop = new CancellationTokenSource();
                var loop = Task.Run(async () =>
                {
                    while (!trackerStop.IsCancellationRequested)
                    {
                        try
                        {
                            using var socket = await tracker.AcceptTcpClientAsync(trackerStop.Token);
                            using var stream = socket.GetStream();
                            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen:true);
                            while (await reader.ReadLineAsync(trackerStop.Token) is { Length: > 0 }) { }
                            byte[] response = [..Encoding.ASCII.GetBytes("d8:intervali60e5:peers6:"), 127, 0, 0, 1,
                                (byte)(port >> 8), (byte)(port & 255), (byte)'e'];
                            byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {response.Length}\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(header, trackerStop.Token);
                            await stream.WriteAsync(response, trackerStop.Token);
                        }
                        catch (OperationCanceledException) { break; }
                        catch (IOException) { }
                        catch (SocketException) when (trackerStop.IsCancellationRequested) { break; }
                    }
                });
                try
                {
                    var magnet = new MagnetLink(torrent.InfoHashes, torrent.Name,
                        new[] { $"http://127.0.0.1:{trackerPort}/announce" }, null, null);
                    byte[] retrieved = await service.ResolveMagnetAsync(magnet.ToV1String(), timeout.Token);
                    Assert.Equal(torrent.InfoHashes.V1, Torrent.Load(retrieved).InfoHashes.V1);
                    Assert.Empty(download!.Torrents);
                }
                finally { trackerStop.Cancel(); tracker.Stop(); await loop; }

                id = await service.AddAsync(metadata, output, selection, true);
                var job = Assert.Single(download!.Torrents);
                await job.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{port}")));
                await Wait(() => service.Views().Single().Complete, timeout.Token);
                await service.StopCompletedAsync();
                await Wait(() => job.State == TorrentState.Stopped, timeout.Token);
                var view = Assert.Single(service.Views());
                Assert.False(view.Record.Wanted);
                firstPath = job.Files.Single(f => Path.GetFileName(f.Path) == "a.bin").FullPath;
                secondPath = job.Files.Single(f => Path.GetFileName(f.Path) == "b.bin").DownloadCompleteFullPath;
                Assert.Equal(a, File.ReadAllBytes(firstPath));
                Assert.False(job.Files.Single(f => Path.GetFileName(f.Path) == "b.bin").BitField.AllTrue);
            }
            await using (var restored = NewService())
            {
                await restored.RestoreAsync();
                var view = Assert.Single(restored.Views());
                Assert.Equal(id, view.Record.Id);
                Assert.Equal(selection, view.Record.Selection);
                Assert.Equal(TorrentState.Stopped, view.State);
                var next = torrent.Files.ToDictionary(f => f.Path, _ => Priority.Normal);
                await restored.SetSelectionAsync(id, next, false);
                await restored.ControlAsync(id, true);
                var job = Assert.Single(download!.Torrents);
                await job.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{port}")));
                await Wait(() => restored.Views().Single().Complete, timeout.Token);
                await restored.StopCompletedAsync();
                Assert.Equal(b, File.ReadAllBytes(secondPath));
                Assert.Equal(a, File.ReadAllBytes(firstPath));
                await restored.RemoveAsync(id);
                Assert.Empty(restored.Views());
                Assert.True(File.Exists(firstPath));
                Assert.True(File.Exists(secondPath));
            }
            await manager.StopAsync();
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Theory]
    [InlineData("magnet:?xt=urn:btih:0123456789012345678901234567890123456789", true)]
    [InlineData("https://example.com/example.torrent?ticket=abc", true)]
    [InlineData("file:///C:/Users/example/file.torrent", false)]
    [InlineData("https://example.com/page", false)]
    public void Torrent_bridge_accepts_only_magnet_or_torrent_links(string url, bool expected)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new { v = BridgeProtocol.Version, id = "torrent-test", type = "torrent-add", url, page = "https://example.com/" });
        Assert.Equal(expected, BridgeProtocol.TryParse(json, out var request, out _));
        if (expected) Assert.Equal(url, request.Url);
    }
}
