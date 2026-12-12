using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Vesper.Engine;

internal static class MediaRecoveryChecks
{
    internal static async Task RunAsync(string fixture)
    {
        foreach (JobKind kind in new[] { JobKind.Hls, JobKind.Dash })
        {
            string root = Directory.CreateTempSubdirectory("vesper-native-recovery-").FullName;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                CancellationToken ct = deadline.Token;
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                string Url(string name) => $"http://127.0.0.1:{port}/{name}";
                string[] names = ["av-init.mp4", "av-1.m4s", "av-2.m4s", "av-3.m4s"];
                var files = names.ToDictionary(n => "/" + n, n => File.ReadAllBytes(Path.Combine(fixture, n)));
                byte[] expected = names.SelectMany(n => files["/" + n]).ToArray();
                files["/index.m3u8"] = Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n" +
                    "#EXT-X-MAP:URI=\"av-init.mp4\"\n" +
                    string.Concat(names.Skip(1).Select(n => $"#EXTINF:1,\n{n}\n")) + "#EXT-X-ENDLIST\n");
                var hits = new ConcurrentDictionary<string, int>();
                int expired = 1;
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task server = Serve(listener, files, hits, () => Volatile.Read(ref expired) != 0, stop.Token);
                try
                {
                    string output = Path.Combine(root, "downloads");
                    Directory.CreateDirectory(output);
                    var options = new EngineOptions
                    {
                        DataDirectory = Path.Combine(root, "data"), DefaultFolder = output,
                        AllowPrivateNetworks = true, Proxy = ProxyMode.Direct,
                        CheckpointBytes = 1, CheckpointInterval = TimeSpan.FromMilliseconds(100)
                    };
                    var plan = new DashDownloadPlan
                    {
                        RepresentationId = "av-source-muxed", Provider = "fixture", MediaId = "av",
                        Initialization = new DashFragment(Url(names[0])),
                        Fragments = names.Skip(1).Select(n => new DashFragment(Url(n))).ToArray(),
                        RequireAudio = true, RequireVideo = true
                    };
                    Guid id;
                    long committed;
                    string partial;
                    using (var engine = DownloadEngine.Start(options))
                    {
                        var added = engine.Add(new AddRequest(Url(kind == JobKind.Hls ? "index.m3u8" : "manifest.mpd"),
                            FileName: "fixture.mp4", Kind: kind, MediaProvider: "fixture",
                            MediaPlanJson: kind == JobKind.Dash ? plan.ToJson() : null,
                            MediaId: "av", MediaFormatId: kind == JobKind.Dash ? plan.RepresentationId : null));
                        Require(added.Ok, added.Message);
                        id = added.JobId;
                        var waiting = await Wait(engine, id, JobState.NeedsLink, ct);
                        committed = waiting.CommittedBytes;
                        partial = waiting.PartialPath;
                        Require(committed > 0 && committed < expected.Length, $"{kind}: no partial committed prefix");
                    }
                    int initHits = hits.GetValueOrDefault("/av-init.mp4");
                    int firstHits = hits.GetValueOrDefault("/av-1.m4s");
                    using (var engine = DownloadEngine.Start(options))
                    {
                        Require(engine.Snapshot(id)?.CommittedBytes == committed, $"{kind}: persisted prefix changed");
                        // Simulate bytes written after the last durable checkpoint.
                        using (var file = new FileStream(partial, FileMode.Append, FileAccess.Write, FileShare.Read))
                            file.Write(new byte[] { 0xA5, 0x5A, 0xC3, 0x3C });
                        Volatile.Write(ref expired, 0);
                        engine.Resume(id);
                        var done = await Wait(engine, id, JobState.Completed, ct);
                        Require(File.ReadAllBytes(done.FinalPath!).SequenceEqual(expected), $"{kind}: recovery output differs");
                        Require(hits.GetValueOrDefault("/av-1.m4s") == firstHits &&
                            hits.GetValueOrDefault("/av-init.mp4") == initHits, $"{kind}: downloaded committed prefix again");
                    }
                    Console.WriteLine($"PASS {kind}: expired fragment, persisted prefix ({committed} bytes), restart, discarded uncommitted tail, exact output");
                }
                finally
                {
                    stop.Cancel();
                    listener.Stop();
                    try { await server; }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                    catch (SocketException) when (stop.IsCancellationRequested) { }
                }
            }
            finally { Directory.Delete(root, true); }
        }
    }

    private static void Require(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }

    private static async Task<JobSnapshot> Wait(DownloadEngine engine, Guid id, JobState state, CancellationToken ct)
    {
        while (true)
        {
            var job = engine.Snapshot(id) ?? throw new InvalidOperationException("Missing job.");
            if (job.State == state) return job;
            if (job.State is JobState.Failed or JobState.NeedsAttention or JobState.Completed)
                throw new InvalidOperationException($"Expected {state}, got {job.State}: {job.Reason} {job.Message}");
            await Task.Delay(30, ct);
        }
    }

    private static async Task Serve(TcpListener listener, Dictionary<string, byte[]> files,
        ConcurrentDictionary<string, int> hits, Func<bool> expired, CancellationToken ct)
    {
        var requests = new List<Task>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var socket = await listener.AcceptTcpClientAsync(ct);
                requests.Add(Reply(socket, files, hits, expired, ct));
            }
        }
        finally { await Task.WhenAll(requests); }
    }

    private static async Task Reply(TcpClient socket, Dictionary<string, byte[]> files,
        ConcurrentDictionary<string, int> hits, Func<bool> expired, CancellationToken ct)
    {
        using (socket)
        {
            try
            {
                using var stream = socket.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                string? request = await reader.ReadLineAsync(ct);
                if (request is null) return;
                while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
                string path = request.Split(' ')[1];
                hits.AddOrUpdate(path, 1, (_, n) => n + 1);
                int status = path == "/av-2.m4s" && expired() ? 403 : files.ContainsKey(path) ? 200 : 404;
                byte[] body = status == 200 ? files[path] : [];
                string mime = path.EndsWith(".m3u8", StringComparison.Ordinal) ? "application/vnd.apple.mpegurl" : "video/mp4";
                byte[] headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Unavailable")}\r\n" +
                    $"Content-Length: {body.Length}\r\nContent-Type: {mime}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers, ct);
                if (!request.StartsWith("HEAD ", StringComparison.Ordinal)) await stream.WriteAsync(body, ct);
            }
            catch (IOException) { /* lookahead can be cancelled by the transfer */ }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }
}
