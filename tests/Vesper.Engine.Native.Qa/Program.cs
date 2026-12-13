using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Vesper.Engine;
using Vesper.Intelligence;
using Vesper.MediaResolver.Discovery;
using Vesper.MediaResolver.Formats;
using Vesper.MediaResolver.Rules;

[assembly: SupportedOSPlatform("windows")]


// Only this explicitly matched, loopback-only benchmark permits a managed control.
if (args is ["--compare-throughput", string comparisonWorkload, string comparisonFixture] && comparisonWorkload is ("fast" or "short" or "long"))
{
    Console.WriteLine($"CONTROL dynamicCode={System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported}");
    await AdaptiveTransferChecks.RunAsync(16, early: true, workload: comparisonWorkload,
        fixtureExecutable: Path.GetFullPath(comparisonFixture));
    return;
}
if (System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported || JsonSerializer.IsReflectionEnabledByDefault)
    throw new InvalidOperationException("The qualification must run as Native AOT with reflection serialization disabled.");
if (args.Length == 3 && args[0] == "--profile-http" && int.TryParse(args[2], out int window))
{
    await TransportProfileChecks.RunAsync(args[1], window);
    return;
}
if (args.Length == 5 && args[0] == "--profile-media" && long.TryParse(args[3], out long length))
{
    await MediaProfileChecks.RunAsync(args[1], args[2], length, args[4]);
    return;
}
if (args is ["--stress-overlapped-allocator", string secondsText, string threadsText] &&
    int.TryParse(secondsText, out int seconds) && seconds is >= 1 and <= 60 &&
    int.TryParse(threadsText, out int threads) && threads is >= 2 and <= 32)
{
    OverlappedAllocationChecks.Run(seconds, threads); return;
}
if (args is ["--stress-native-io-soak", string roundsText] &&
    int.TryParse(roundsText, out int rounds) && rounds is >= 1 and <= 64)
{
    await AdaptiveTransferChecks.StressSoakAsync(rounds);
    return;
}
if (args.Length != 1) throw new ArgumentException("Expected media fixtures directory.");
if (args[0] == "--serve-adaptive")
{
    await AdaptiveTransferChecks.ServeFixtureAsync();
    return;
}
if (args[0].StartsWith("--profile-adaptive-", StringComparison.Ordinal) &&
    int.TryParse(args[0]["--profile-adaptive-".Length..], out int limit) && limit is 8 or 16 or 24)
{
    await AdaptiveTransferChecks.RunAsync(limit);
    return;
}
if (args[0].StartsWith("--profile-adaptive-combined-", StringComparison.Ordinal) &&
    int.TryParse(args[0]["--profile-adaptive-combined-".Length..], out int combinedLimit) && combinedLimit is 8 or 16 or 24)
{
    await AdaptiveTransferChecks.RunAsync(combinedLimit, combined: true);
    return;
}
if (args[0] == "--serve-batch")
{
    await AdaptiveTransferChecks.ServeFixtureAsync(batch: true);
    return;
}
if (args[0] is "--frontier-fairness" or "--frontier-fairness-cap4"
    or "--frontier-shared" or "--frontier-shared-cap4"
    or "--frontier-backoff" or "--frontier-backoff-cap4")
{
    await AdaptiveTransferChecks.RunFrontierFairnessAsync(args[0].EndsWith("-cap4", StringComparison.Ordinal),
        bottleneck: args[0].Contains("-shared", StringComparison.Ordinal), backoff: args[0].Contains("-backoff", StringComparison.Ordinal));
    return;
}
if (args[0] is "--frontier-fast" or "--frontier-fast-grouped"
    or "--frontier-paced" or "--frontier-paced-grouped"
    or "--frontier-norange" or "--frontier-norange-grouped")
{
    string workload = args[0].Contains("-paced", StringComparison.Ordinal) ? "paced"
        : args[0].Contains("-norange", StringComparison.Ordinal) ? "norange" : "fast";
    await AdaptiveTransferChecks.RunFrontierBatchAsync(workload, args[0].EndsWith("-grouped", StringComparison.Ordinal));
    return;
}
if (args[0] is "--profile-batch" or "--profile-batch-grouped" or "--profile-batch-large" or "--profile-batch-large-grouped"
    or "--profile-small")
{
    await AdaptiveTransferChecks.RunBatchAsync(args[0].EndsWith("-grouped", StringComparison.Ordinal),
        args[0].StartsWith("--profile-small", StringComparison.Ordinal),
        args[0].Contains("-large", StringComparison.Ordinal));
    return;
}
if (args[0] is "--profile-ramp-short" or "--profile-ramp-short-early" or "--profile-ramp-long" or "--profile-ramp-long-early"
    or "--profile-ramp-fast" or "--profile-ramp-fast-early")
{
    string workload = args[0].Contains("-short", StringComparison.Ordinal) ? "short"
        : args[0].Contains("-fast", StringComparison.Ordinal) ? "fast" : "long";
    await AdaptiveTransferChecks.RunAsync(16, args[0].EndsWith("-early", StringComparison.Ordinal), workload);
    return;
}
if (args[0] is "--profile-t1-short" or "--profile-t1-short-enabled"
    or "--profile-t1-long" or "--profile-t1-long-enabled"
    or "--profile-t1-fast" or "--profile-t1-fast-enabled")
{
    string workload = args[0].Contains("-short", StringComparison.Ordinal) ? "short"
        : args[0].Contains("-fast", StringComparison.Ordinal) ? "fast" : "long";
    await AdaptiveTransferChecks.RunAsync(16, true, workload, setupDelay: args[0].EndsWith("-enabled", StringComparison.Ordinal));
    return;
}
if (args[0] is "--stress-native-io" or "--stress-native-io-buffered"
    or "--stress-native-io-combined" or "--stress-native-io-combined-buffered")
{
    await AdaptiveTransferChecks.StressCancellationAsync(args[0].EndsWith("-buffered", StringComparison.Ordinal), args[0].Contains("-combined", StringComparison.Ordinal));
    return;
}
if (args[0] is "--profile-bounded-short" or "--profile-bounded-short-buffered"
    or "--profile-bounded-long" or "--profile-bounded-long-buffered"
    or "--profile-bounded-fast" or "--profile-bounded-fast-buffered")
{
    string workload = args[0].Contains("-short", StringComparison.Ordinal) ? "short"
        : args[0].Contains("-fast", StringComparison.Ordinal) ? "fast" : "long";
    await AdaptiveTransferChecks.RunAsync(16, true, workload, true,
        args[0].EndsWith("-buffered", StringComparison.Ordinal));
    return;
}
string fixture = Path.GetFullPath(args[0]);
string root = Path.Combine(Path.GetTempPath(), "vesper-engine-native-qa-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
CancellationToken ct = deadline.Token;
try
{
    var message = BrowserMessageParser.Parse("""{"schema":"vesper.discovery/1","pageUrl":"https://example.com/"}""");
    Require(message.Candidates.Count == 0 && message.Subtitles.Count == 0 && message.AudioTracks.Count == 0, "Sparse discovery defaults");
    var prefs = PreferenceStore.FromJson("""{"Default":{},"Sites":{},"Items":{}}""");
    Require(prefs.Default.AllowMuxing && prefs.Default.VideoCodecs.Count == 0 && prefs.Default.SuitableMinHeight == 480, "Sparse preference defaults");
    Require(PreferenceStore.FromJson(prefs.ToJson()).Default.AllowMuxing, "Preference roundtrip");
    Require(new RulePackStore().Current.Rules.Count > 0, "Embedded rule pack");
    Console.WriteLine("PASS discovery, preferences and embedded rules");

    string learnerPath = Path.Combine(root, "learner.json");
    var learner = new OnlineLearner(learnerPath);
    learner.RecordRouteOutcome("example.com", "direct", true, 500);
    Require(File.Exists(learnerPath), "Learner persisted");
    var restored = new OnlineLearner(learnerPath);
    restored.RecordRouteOutcome("example.com", "direct", true, 600);
    Require(File.ReadAllText(learnerPath).Contains("Receipts"), "Learner reopened");
    Console.WriteLine("PASS protected intelligence persistence");

    using (var watcher = new NetworkCostWatcher(_ => { }))
        Console.WriteLine("PASS Windows network-cost subscription: " + watcher.Status);

    byte[] audio = [.. File.ReadAllBytes(Path.Combine(fixture, "audio-init.mp4")), .. File.ReadAllBytes(Path.Combine(fixture, "audio-1.m4s"))];
    byte[] binary = Enumerable.Range(0, 512 * 1024).Select(i => (byte)(i * 37)).ToArray();
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var serving = CancellationTokenSource.CreateLinkedTokenSource(ct);
    Task server = Serve(listener, binary, audio, serving.Token);
    string download = Path.Combine(root, "downloads");
    Directory.CreateDirectory(download);
    var options = new EngineOptions
    {
        DataDirectory = Path.Combine(root, "data"), DefaultFolder = download,
        AllowPrivateNetworks = true, Proxy = ProxyMode.Direct, EnableDevelopmentTrace = true
    };
    Guid fileId, audioId;
    try
    {
        using (var engine = DownloadEngine.Start(options))
        {
            var added = engine.Add(new AddRequest($"http://127.0.0.1:{port}/file", FileName: "fixture.bin"));
            Require(added.Ok, added.Message);
            fileId = added.JobId;
            var done = await Completed(engine, fileId, ct);
            Require(File.ReadAllBytes(done.FinalPath!).SequenceEqual(binary), "HTTP bytes");
            var converted = engine.Add(new AddRequest($"http://127.0.0.1:{port}/audio.mp4", FileName: "audio.mp4", MediaProvider: "fixture", Output: MediaOutput.Wav));
            Require(converted.Ok, converted.Message);
            audioId = converted.JobId;
            var wave = await Completed(engine, audioId, ct);
            using var output = File.OpenRead(wave.FinalPath!);
            var info = WaveAudio.Read(output);
            Require(info.Duration > 0 && info.SampleRate > 0 && info.Channels > 0, "Valid decoded WAV");
            Console.WriteLine($"PASS exact HTTP download and real Media Foundation WAV: {info.SampleRate} Hz, {info.Channels} channels");
        }
        using (var engine = DownloadEngine.Start(options))
        {
            Require(engine.Snapshot(fileId)?.State == JobState.Completed && engine.Snapshot(audioId)?.State == JobState.Completed, "Durable database state");
            Require(File.ReadAllBytes(engine.Snapshot(fileId)!.FinalPath!).SequenceEqual(binary), "Restart byte identity");
        }
        Require(Directory.EnumerateFiles(options.DataDirectory, "development-trace.jsonl", SearchOption.AllDirectories).Any(), "Development trace persisted");
        Console.WriteLine("PASS SQLite restart, exact-byte identity and trace");
    }
    finally
    {
        serving.Cancel();
        listener.Stop();
        try { await server; } catch (OperationCanceledException) { } catch (SocketException) when (serving.IsCancellationRequested) { }
    }
    await MediaRecoveryChecks.RunAsync(fixture);
    Console.WriteLine("ALL NATIVE ENGINE QUALIFICATION CHECKS PASSED");
}
finally { Directory.Delete(root, true); }

static void Require(bool ok, string description)
{
    if (!ok) throw new InvalidOperationException(description);
}

static async Task<JobSnapshot> Completed(DownloadEngine engine, Guid id, CancellationToken ct)
{
    while (true)
    {
        var job = engine.Snapshot(id) ?? throw new InvalidOperationException("Missing job.");
        if (job.State == JobState.Completed) return job;
        if (job.State is JobState.Failed or JobState.NeedsAttention)
            throw new InvalidOperationException($"{job.State}: {job.Reason} {job.Message}");
        await Task.Delay(25, ct);
    }
}

static async Task Serve(TcpListener listener, byte[] binary, byte[] audio, CancellationToken ct)
{
    while (!ct.IsCancellationRequested)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(ct);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
        string? request = await reader.ReadLineAsync(ct);
        if (request is null) continue;
        string? header;
        while (!string.IsNullOrEmpty(header = await reader.ReadLineAsync(ct))) { }
        bool isAudio = request.Contains("/audio.mp4", StringComparison.Ordinal);
        byte[] body = isAudio ? audio : binary;
        byte[] headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {(isAudio ? "audio/mp4" : "application/octet-stream")}\r\nContent-Length: {body.Length}\r\nETag: \"native-qa\"\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(headers, ct);
        if (!request.StartsWith("HEAD ", StringComparison.Ordinal)) await stream.WriteAsync(body, ct);
    }
}
