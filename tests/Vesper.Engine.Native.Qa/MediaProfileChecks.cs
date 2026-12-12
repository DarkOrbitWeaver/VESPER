using System.Diagnostics;
using System.Security.Cryptography;
using Vesper.Engine;

internal static class MediaProfileChecks
{
    internal static async Task RunAsync(string address, string protocol, long length, string digest)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !uri.IsLoopback ||
            uri.Scheme != "http" || protocol is not ("hls" or "dash") ||
            length <= 0 || length > 64L * 1024 * 1024 || digest.Length != 64 || !digest.All(Uri.IsHexDigit))
            throw new ArgumentException("Expected a bounded loopback media fixture.");

        string root = Directory.CreateTempSubdirectory("vesper-native-media-profile-").FullName;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            string output = Path.Combine(root, "downloads");
            Directory.CreateDirectory(output);
            var options = new EngineOptions
            {
                DataDirectory = Path.Combine(root, "data"), DefaultFolder = output,
                AllowPrivateNetworks = true, Proxy = ProxyMode.Direct,
                MaxConnectionsPerJob = 6, MaxConnectionsPerHost = 8
            };
            string Url(string name) => new Uri(uri, name).AbsoluteUri;
            var plan = new DashDownloadPlan
            {
                RepresentationId = "av-fixture", Provider = "fixture", MediaId = "av",
                Initialization = new DashFragment(Url("av-init.mp4")),
                Fragments = Enumerable.Range(1, 3).Select(i => new DashFragment(Url($"av-{i}.m4s"))).ToArray(),
                RequireAudio = true, RequireVideo = true
            };
            using var engine = DownloadEngine.Start(options);
            using var process = Process.GetCurrentProcess();
            process.Refresh();
            long baselinePrivate = process.PrivateMemorySize64, baselineWs = process.WorkingSet64;
            long peakPrivate = baselinePrivate, peakWs = baselineWs;
            int peakSlots = 0;
            var watch = Stopwatch.StartNew();
            var added = engine.Add(new AddRequest(Url(protocol == "hls" ? "index.m3u8" : "manifest.mpd"),
                FileName: "fixture.mp4", Kind: protocol == "hls" ? JobKind.Hls : JobKind.Dash,
                MediaProvider: "fixture", MediaPlanJson: protocol == "dash" ? plan.ToJson() : null,
                MediaId: "av", MediaFormatId: protocol == "dash" ? plan.RepresentationId : null));
            if (!added.Ok) throw new InvalidOperationException(added.Message);
            JobSnapshot done;
            while (true)
            {
                done = engine.Snapshot(added.JobId) ?? throw new InvalidOperationException("Missing job.");
                process.Refresh();
                peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
                peakWs = Math.Max(peakWs, process.WorkingSet64);
                peakSlots = Math.Max(peakSlots, engine.MediaBufferUsage.Slots);
                if (done.State == JobState.Completed) break;
                if (JobStates.NeedsUser(done.State)) throw new InvalidOperationException($"{done.State}: {done.Message}");
                await Task.Delay(5, deadline.Token);
            }
            watch.Stop();
            using var file = File.OpenRead(done.FinalPath!);
            if (file.Length != length || !Convert.ToHexString(SHA256.HashData(file)).Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Media fixture output changed.");
            if (engine.MediaBufferUsage != (0, 0L))
                throw new InvalidOperationException("Media lease retained.");
            Console.WriteLine($"MEDIA protocol={protocol} elapsedMs={watch.Elapsed.TotalMilliseconds:F2} bytes={length} baselinePrivate={baselinePrivate} peakPrivate={peakPrivate} baselineWorkingSet={baselineWs} peakWorkingSet={peakWs} peakSlots={peakSlots} peakReserved={engine.MediaBufferPeakBytes} verified=true");
        }
        finally { Directory.Delete(root, true); }
    }
}
