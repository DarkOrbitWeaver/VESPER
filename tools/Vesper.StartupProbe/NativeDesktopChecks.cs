using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MonoTorrent;
using MonoTorrent.Client;
using VESPER;
using Vesper.Engine;

namespace Vesper.StartupProbe;

// These checks exercise the actual desktop assembly. Never register the test
// helper or use the normal profile, mutex, pipe, public peers or downloads.
internal static class NativeDesktopChecks
{
    private static void Require(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);

    private static void RequireNative() => Require(!RuntimeFeature.IsDynamicCodeSupported &&
        !JsonSerializer.IsReflectionEnabledByDefault, "This gate requires Native AOT.");

    internal static int TorrentPicker(string captureDirectory)
    {
        RequireNative();
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        string root = Path.GetFullPath(captureDirectory);
        Directory.CreateDirectory(root);
        var files = new TorrentFileView[] { new("Content.bin", 4L * 1024 * 1024 * 1024, Priority.High, 0),
            new(@"Extras\Manual.pdf", 12345, Priority.Low, 0), new("Optional.zip", 123456, Priority.DoNotDownload, 0) };
        foreach (bool dark in new[] { true, false })
        {
            var prefs = new VesperPreferences { Theme = dark ? ThemeChoice.Dark : ThemeChoice.Light };
            // Use the normal preferences/palette path, not a mock renderer.
            using var form = new TorrentFilesForm("Example torrent", files, Path.GetTempPath(), prefs, false);
            form.Show();
            Application.DoEvents();
            form.PerformLayout();
            var list = form.FileList;
            Require(list.SelectedCount == 2, "Initial selection");
            int y = UiKit.Scale(list, 44) * 2 + UiKit.Scale(list, 20);
            nint coordinates = (y << 16) | UiKit.Scale(list, 24);
            SendMessage(list.Handle, 0x0200, 0, coordinates);
            SendMessage(list.Handle, 0x0201, 1, coordinates);
            SendMessage(list.Handle, 0x0202, 0, coordinates);
            Application.DoEvents();
            Require(list.SelectedCount == 3, "Select optional row");
            list.SelectAll(false);
            Require(list.SelectedCount == 0, "Clear all");
            list.SelectAll(true);
            var selection = list.GetSelection();
            Require(selection["Content.bin"] == Priority.High && selection[@"Extras\Manual.pdf"] == Priority.Low
                && selection["Optional.zip"] == Priority.Normal, "Priorities not preserved");
            list.ToggleRow(2);
            using var bitmap = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bitmap, form.ClientRectangle);
            bitmap.Save(Path.Combine(root, dark ? "torrent-picker-dark.png" : "torrent-picker-light.png"), System.Drawing.Imaging.ImageFormat.Png);
            form.Close();
        }
        Console.WriteLine("PASS actual native torrent picker rendering and selection, no binding");
        return 0;
    }

    // Explicit opt-in: official public Linux distribution metadata only, no payload.
    internal static async Task<int> PublicTorrentAsync(string metadataPath)
    {
        RequireNative();
        byte[] original = await File.ReadAllBytesAsync(metadataPath);
        var torrent = Torrent.Load(original);
        TorrentTransfers.ValidateMetadata(torrent);
        Require(torrent.Name.StartsWith("ubuntu-", StringComparison.OrdinalIgnoreCase) && torrent.Name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase), "Expected official Ubuntu ISO metadata.");
        string[] trackers = torrent.AnnounceUrls.SelectMany(x => x).Distinct().ToArray();
        Console.WriteLine($"PUBLIC metadata={original.Length} trackers={trackers.Length} files={torrent.Files.Count}");
        var magnet = new MagnetLink(torrent.InfoHashes, torrent.Name, trackers, null, null);
        string root = Directory.CreateTempSubdirectory("vesper-public-metadata-").FullName;
        try
        {
            await using var service = new TorrentTransfers(root, true, 0);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var watch = Stopwatch.StartNew();
            try
            {
                byte[] received = await service.ResolveMagnetAsync(magnet.ToV1String(), deadline.Token);
                Require(Torrent.Load(received).InfoHashes.Equals(torrent.InfoHashes), "Metadata hash mismatch.");
                Console.WriteLine($"PUBLIC result=verified elapsedMs={watch.Elapsed.TotalMilliseconds:F0}");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                Console.WriteLine($"PUBLIC result=timeout elapsedMs={watch.Elapsed.TotalMilliseconds:F0}");
            }
            var progress = service.Discovery;
            Console.WriteLine($"PUBLIC discovery started={progress.Started} replies={progress.Replies} failed={progress.Failed} peers={progress.AdvertisedPeers} attempts={progress.PeerAttempts} dhtSent={progress.DhtSent} dhtReceived={progress.DhtReceived} blocked={progress.Blocked}");
            await service.ReleaseUnusedClientAsync();
            Require(!service.HasLiveClient, "Public metadata client retained.");
            Console.WriteLine("PUBLIC released=true payload=false");
            return 0;
        }
        finally { Directory.Delete(root, true); }
    }

    internal static async Task<int> TorrentsAsync()
    {
        RequireNative();
        string root = Directory.CreateTempSubdirectory("vesper-native-desktop-torrent-").FullName;
        try
        {
            string source = Path.Combine(root, "source");
            Directory.CreateDirectory(source);
            byte[] a = new byte[1024 * 1024], b = new byte[1024 * 1024];
            new Random(17).NextBytes(a); new Random(18).NextBytes(b);
            File.WriteAllBytes(Path.Combine(source, "a.bin"), a);
            File.WriteAllBytes(Path.Combine(source, "b.bin"), b);
            string metadataPath = Path.Combine(root, "fixture.torrent");
            await new TorrentCreator().CreateAsync(new TorrentFileSource(source), metadataPath);
            byte[] metadata = File.ReadAllBytes(metadataPath);
            var torrent = Torrent.Load(metadata);
            TorrentTransfers.ValidateMetadata(torrent);
            int port;
            using (var listener = new TcpListener(IPAddress.Loopback, 0))
            {
                listener.Start();
                port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            using var seedPolicy = new TorrentNetworkPolicy(true);
            using var downloadPolicy = new TorrentNetworkPolicy(true);
            using var seed = Loopback(Path.Combine(root, "seed-cache"), port, seedPolicy.Factories());
            var manager = await seed.AddAsync(torrent, Path.Combine(root, "seed"),
                new TorrentSettingsBuilder { AllowDht = false, AllowPeerExchange = false }.ToSettings());
            foreach (var file in manager.Files)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file.FullPath)!);
                File.Copy(Path.Combine(source, Path.GetFileName(file.Path)), file.FullPath);
            }
            await manager.StartAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await Wait(() => manager.State == TorrentState.Seeding, deadline.Token);
            string data = Path.Combine(root, "data"), output = Path.Combine(root, "output");
            Directory.CreateDirectory(output);
            ClientEngine? downloader = null;
            TorrentTransfers NewService() => new(data, true, 0,
                createClient: () => downloader = Loopback(Path.Combine(data, "cache"), 0, downloadPolicy.Factories()));
            var selection = torrent.Files.ToDictionary(f => f.Path,
                f => Path.GetFileName(f.Path) == "a.bin" ? Priority.High : Priority.DoNotDownload);
            Guid id;
            string first, second;
            await using (var service = NewService())
            {
                id = await service.AddAsync(metadata, output, selection, true);
                var job = downloader!.Torrents.Single();
                await job.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{port}")));
                await Wait(() => service.Views().Single().Complete, deadline.Token);
                first = job.Files.Single(f => Path.GetFileName(f.Path) == "a.bin").FullPath;
                second = job.Files.Single(f => Path.GetFileName(f.Path) == "b.bin").DownloadCompleteFullPath;
                Require(!job.Files.Single(f => Path.GetFileName(f.Path) == "b.bin").BitField.AllTrue, "Unselected file downloaded");
                await service.StopCompletedAsync();
                Require(!service.HasLiveClient && downloader.Disposed, "Torrent client not released");
                Require(File.ReadAllBytes(first).SequenceEqual(a), "First selected file bytes differ");
                Require(service.Views().Single().Complete && !service.Views().Single().Record.Wanted, "Dormant state");
            }
            await using (var restored = NewService())
            {
                await restored.RestoreAsync();
                var view = restored.Views().Single();
                Require(!restored.HasLiveClient && view.Complete && view.Record.Id == id && view.State == TorrentState.Stopped,
                    "Dormant restore state");
                Require(selection.All(pair => view.Record.Selection.TryGetValue(pair.Key, out var value) && value == pair.Value)
                    && selection.Count == view.Record.Selection.Count, "Restored selection");
                await restored.SetSelectionAsync(id, torrent.Files.ToDictionary(f => f.Path, _ => Priority.Normal), false);
                Require(!restored.HasLiveClient && !restored.Views().Single().Complete, "Expanded selection");
                await restored.ControlAsync(id, true);
                Require(restored.HasLiveClient, "Resume did not create client");
                await downloader!.Torrents.Single().AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{port}")));
                await Wait(() => restored.Views().Single().Complete, deadline.Token);
                await restored.StopCompletedAsync();
                Require(!restored.HasLiveClient && downloader.Disposed, "Resumed client not released");
                Require(File.ReadAllBytes(first).SequenceEqual(a) && File.ReadAllBytes(second).SequenceEqual(b), "Resumed torrent bytes differ");
                await restored.RemoveAsync(id);
                Require(restored.Views().Length == 0 && File.Exists(first) && File.Exists(second), "Remove deleted payload");
            }
            await manager.StopAsync();
            // Reproduce a tracker that receives packets but never replies, as can
            // happen on a filtered network. Real native sockets and metadata manager.
            using (var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var policy = new TorrentNetworkPolicy(true))
            using (var client = Loopback(Path.Combine(root, "silent-cache"), 0, policy.Factories()))
            using (var cancellation = new CancellationTokenSource())
            {
                var hash = MagnetLink.Parse("magnet:?xt=urn:btih:0123456789012345678901234567890123456789").InfoHashes;
                var magnet = new MagnetLink(hash, "Local fixture",
                    new[] { $"udp://127.0.0.1:{((IPEndPoint)silent.Client.LocalEndPoint!).Port}/announce" }, null, null);
                policy.BeginMetadata(hash, cancellation.Token);
                var pending = client.DownloadMetadataAsync(magnet, cancellation.Token);
                try
                {
                    await silent.ReceiveAsync(deadline.Token);
                    var watch = Stopwatch.StartNew();
                    cancellation.Cancel();
                    try
                    {
                        await pending.WaitAsync(TimeSpan.FromSeconds(4));
                        throw new InvalidOperationException("Canceled native lookup succeeded.");
                    }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                    Require(!client.Contains(hash), "Canceled metadata manager retained.");
                    Require(silent.Available == 0, "Unexpected UDP traffic after cancellation.");
                    Console.WriteLine($"PASS native silent-tracker cancellation: {watch.Elapsed.TotalMilliseconds:F1} ms");
                }
                finally { cancellation.Cancel(); policy.EndMetadata(); }
            }
            Console.WriteLine("PASS native desktop TorrentTransfers: select, exact bytes, dormant restore, resume, removal");
            return 0;
        }
        finally { Directory.Delete(root, true); }
    }
    // Matched independent seeder benchmark: only a fixed-size synthetic
    // file and a loopback peer. Real production TorrentTransfers ownership.
    internal static async Task<int> LocalTorrentComparison(string metadataPath, int port, string digest)
    {
        RequireNative();
        byte[] metadata = File.ReadAllBytes(metadataPath);
        var torrent = Torrent.Load(metadata);
        Require(torrent.Files.Count == 1 && torrent.Files[0].Path == "vesper-peer-fixture.bin"
            && torrent.Size == 64L * 1024 * 1024 && !torrent.AnnounceUrls.SelectMany(x => x).Any()
            && port is > 0 and <= 65535, "Invalid controlled peer fixture.");
        string root = Directory.CreateTempSubdirectory("vesper-peer-compare-").FullName;
        try
        {
            string data = Path.Combine(root, "data"), output = Path.Combine(root, "output");
            Directory.CreateDirectory(output);
            using var policy = new TorrentNetworkPolicy(true);
            ClientEngine? client = null;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var watch = Stopwatch.StartNew();
            await using var service = new TorrentTransfers(data, true, 0, createClient: () =>
                client = Loopback(Path.Combine(data, "cache"), 0, policy.Factories(), productionLimits: true));
            await service.AddAsync(metadata, output, torrent.Files.ToDictionary(f => f.Path, _ => Priority.Normal), true);
            var job = client!.Torrents.Single();
            await job.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{port}")));
            await Wait(() => service.Views().Single().Complete, deadline.Token);
            string file = job.Files.Single().FullPath;
            double elapsed = watch.Elapsed.TotalMilliseconds;
            await service.StopCompletedAsync();
            await using var input = File.OpenRead(file);
            Require(Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(input, deadline.Token))
                .Equals(digest, StringComparison.OrdinalIgnoreCase), "Peer fixture digest mismatch");
            Console.WriteLine($"LOCAL engine=VESPER bytes={input.Length} elapsedMs={elapsed:F0} MiBps={64/(elapsed/1000):F2} hash=verified");
            return 0;
        }
        finally { Directory.Delete(root, true); }
    }

    private static ClientEngine Loopback(string cache, int port, Factories factories, bool productionLimits = false)
    {
        var settings = new EngineSettingsBuilder
        {
            CacheDirectory = cache, AllowPortForwarding = false, AllowLocalPeerDiscovery = false,
            AutoSaveLoadDhtCache = false, AutoSaveLoadFastResume = true, FastResumeMode = FastResumeMode.Accurate,
            DhtEndPoint = null, UsePartialFiles = true
        };
        if (productionLimits)
        {
            settings.MaximumConnections = 80;
            settings.MaximumOpenFiles = 32;
            settings.DiskCacheBytes = 4 * 1024 * 1024;
        }
        settings.ListenEndPoints.Clear();
        settings.ListenEndPoints.Add("ipv4", new IPEndPoint(IPAddress.Loopback, port));
        return new ClientEngine(settings.ToSettings(), factories);
    }

    private static async Task Wait(Func<bool> condition, CancellationToken ct)
    {
        while (!condition()) await Task.Delay(30, ct);
    }

    internal static int Browser(string node, string script, string helper, string chrome, bool retainedMedia, bool variants = false, bool archives = false)
    {
        RequireNative();
        foreach (string path in new[] { node, script, helper, chrome })
            Require(File.Exists(path), "Missing QA dependency: " + path);
        Require(Path.GetFileName(helper) == "vesper-qa-host.exe" &&
            !File.Exists(Path.Combine(Path.GetDirectoryName(helper)!, "VESPER.exe")), "Expected isolated helper");
        string root = Directory.CreateTempSubdirectory("vesper-native-desktop-browser-").FullName;
        string data = Path.Combine(root, "data"), downloads = Path.Combine(root, "downloads");
        Directory.CreateDirectory(downloads);
        Environment.SetEnvironmentVariable("VESPER_TEST_DATA_DIRECTORY", data);
        string pipe = "vesper-qa-" + Guid.NewGuid().ToString("N");
        int result = 1;
        try
        {
            ApplicationConfiguration.Initialize();
            var preferences = new VesperPreferences { DefaultFolder = downloads, CloseToTray = false, WatchClipboard = false };
            DownloadEngine? opened = null;
            using var form = Form1.StartWithEngine(preferences, false, () => opened = DownloadEngine.Start(new EngineOptions
            {
                DataDirectory = data, DefaultFolder = downloads, AllowPrivateNetworks = true, Proxy = ProxyMode.Direct
            }), bridgeName: pipe);
            var engine = opened ?? throw new InvalidOperationException("Startup did not open an engine.");
            bool started = false;
            form.Shown += async (_, _) =>
            {
                if (started) return;
                started = true;
                try
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                    var start = new ProcessStartInfo(node) { UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardOutput = true, RedirectStandardError = true };
                    start.ArgumentList.Add(script);
                    start.Environment["CHROME_PATH"] = chrome;
                    start.Environment["VESPER_QA_PIPE"] = pipe;
                    start.Environment["VESPER_QA_HOST"] = helper;
                    start.Environment["VESPER_QA_RESULT"] = Path.Combine(root, "result.json");
                    start.Environment["VESPER_QA_DOWNLOADS"] = downloads;
                    foreach (string key in new[] { "VESPER_QA_PUBLIC_MEDIA", "VESPER_QA_RETAINED_MEDIA", "VESPER_QA_PUBLIC_ARCHIVE",
                        "VESPER_QA_PUBLIC_CASES", "VESPER_QA_DOWNLOAD_VARIANTS" })
                        start.Environment.Remove(key);
                    if (retainedMedia) start.Environment["VESPER_QA_RETAINED_MEDIA"] = "1";
                    if (archives) start.Environment["VESPER_QA_PUBLIC_ARCHIVE"] = "1";
                    if (variants) start.Environment["VESPER_QA_DOWNLOAD_VARIANTS"] = "1";
                    using var process = Process.Start(start)!;
                    var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
                    var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
                    try { await process.WaitForExitAsync(deadline.Token); }
                    finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                    Require(process.ExitCode == 0, (await stdout) + "\n" + (await stderr));
                    using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(start.Environment["VESPER_QA_RESULT"]!, deadline.Token));
                    var rows = doc.RootElement.GetProperty("rows").EnumerateArray().ToArray();
                    Require(rows.Length == (retainedMedia || archives ? 0 : 12) && doc.RootElement.GetProperty("chromeDownloads").GetInt32() == 0, "Chrome capture ownership");
                    byte[] expected = new byte[256 * 1024];
                    for (int i = 0; i < expected.Length; i++) expected[i] = (byte)(i * 31 + (i >> 8));
                    var ids = new HashSet<Guid>();
                    foreach (var row in rows)
                    {
                        Guid id = row.GetProperty("jobId").GetGuid();
                        Require(ids.Add(id), "Duplicate browser job");
                        var snapshot = engine.Snapshot(id);
                        Require(snapshot?.State == JobState.Completed && snapshot.FinalPath is not null, "Browser job did not complete");
                        Require(File.ReadAllBytes(snapshot!.FinalPath!).SequenceEqual(expected), "Browser download bytes differ");
                        Console.WriteLine("BROWSER " + row.GetRawText());
                    }
                    var retained = doc.RootElement.GetProperty("retainedRows").EnumerateArray().ToArray();
                    Require(retained.Length == (retainedMedia ? 1 : 0), "Retained-media receipt count");
                    foreach (var row in retained)
                    {
                        Guid id = row.GetProperty("jobId").GetGuid();
                        Require(ids.Add(id), "Duplicate retained-media job");
                        JobSnapshot? snapshot;
                        while (true)
                        {
                            snapshot = engine.Snapshot(id) ?? throw new InvalidOperationException("Missing retained-media job");
                            if (snapshot.State is JobState.Completed or JobState.Failed or JobState.NeedsAttention or JobState.NeedsLink) break;
                            await Task.Delay(25, deadline.Token);
                        }
                        Require(snapshot.State == JobState.Completed, $"{snapshot.State}: {snapshot.Reason} {snapshot.Message}");
                        string repo = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(script)!, "..", ".."));
                        using var input = File.OpenRead(Path.Combine(repo, "tests", "Vesper.Tests", "Fixtures", "Media", "instinct-mse.mp4"));
                        using var output = File.OpenRead(snapshot.FinalPath!);
                        var original = Mp4Demuxer.Read(input, input.Length, deadline.Token).OrderBy(t => t.Kind).ToArray();
                        var actual = Mp4Demuxer.Read(output, output.Length, deadline.Token).OrderBy(t => t.Kind).ToArray();
                        Require(original.Length == actual.Length && actual.Any(t => t.Kind == TrackKind.Video)
                            && actual.Any(t => t.Kind == TrackKind.Audio), "Retained media lost tracks");
                        int samples = 0;
                        for (int i = 0; i < original.Length; i++)
                        {
                            var a = original[i]; var b = actual[i];
                            Require(a.Kind == b.Kind && a.Codec == b.Codec && a.Samples.Count == b.Samples.Count,
                                "Retained media track or sample count changed");
                            for (int n = 0; n < a.Samples.Count; n++)
                            {
                                var x = a.Samples[n]; var y = b.Samples[n];
                                Require(x.Size == y.Size, "Retained media sample size changed");
                                byte[] left = new byte[x.Size], right = new byte[y.Size];
                                input.Position = x.Offset; input.ReadExactly(left);
                                output.Position = y.Offset; output.ReadExactly(right);
                                Require(left.SequenceEqual(right), "Retained media sample payload changed");
                                samples++;
                            }
                        }
                        Require(samples > 0, "No retained-media samples");
                        Console.WriteLine($"PASS real Chrome retained playback, native body copy: {samples} exact audio/video samples");
                    }
                    var archiveRows = doc.RootElement.GetProperty("archiveRows").EnumerateArray().ToArray();
                    Require(archiveRows.Length == (archives ? 4 : 0), "Public archive and release receipt count");
                    foreach (var row in archiveRows)
                    {
                        Guid id = row.GetProperty("jobId").GetGuid();
                        Require(ids.Add(id), "Duplicate archive job");
                        var snapshot = engine.Snapshot(id);
                        Require(snapshot?.State == JobState.Completed && snapshot.FinalPath is not null, "Archive did not complete");
                        if (row.GetProperty("address").GetString() == "github-release-asset")
                        {
                            using var asset = File.OpenRead(snapshot!.FinalPath!);
                            Require(asset.Length == 40333824 && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(asset)) ==
                                "6876BD3946155DF90ABCDF6781B737661833B4B9D7C705798FCCB1FE6DFA0FF1", "Release asset digest differs");
                            Console.WriteLine("PASS published VESPER setup release asset exact hash and early ownership");
                            continue;
                        }
                        using var zip = System.IO.Compression.ZipFile.OpenRead(snapshot!.FinalPath!);
                        Require(zip.Entries.Any(e => e.Name.StartsWith("README", StringComparison.OrdinalIgnoreCase)), "Public archive content missing");
                        foreach (var entry in zip.Entries)
                        {
                            using var input = entry.Open();
                            input.CopyTo(Stream.Null);
                        }
                        Console.WriteLine("ARCHIVE " + row.GetRawText() + $" bytes={new FileInfo(snapshot.FinalPath!).Length}");
                    }
                    Require(engine.Snapshots().Count == ids.Count && Directory.GetFiles(downloads).Length == ids.Count,
                        "Unexpected published browser files or jobs");
                    string diagnosticId = doc.RootElement.GetProperty("diagnosticId").GetString()!;
                    string diagnostic = engine.ReadLog().Single(line => line.Contains(diagnosticId, StringComparison.OrdinalIgnoreCase));
                    Require(diagnostic.Contains("qa-controlled-source") && diagnostic.Contains("\"contentBuild\":\"2.0.0-aaa.30\"")
                        && diagnostic.Contains("\"objectKind\":\"MediaSourceHandle\"") && !diagnostic.Contains("SECRET")
                        && !diagnostic.Contains("123456789"), "Browser diagnostic roundtrip or scrubbing");
                    Console.WriteLine("PASS diagnostic roundtrip: one scrubbed row");
                    if (!retainedMedia && !archives) Console.WriteLine("PASS 12 real Chrome interception cases via native helper and native Form1; exact bytes, unique jobs");
                    result = 0;
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); }
                finally { form.Close(); }
            };
            Application.Run(form);
            return result;
        }
        finally { Directory.Delete(root, true); }
    }
}
