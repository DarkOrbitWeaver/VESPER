using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Vesper.Engine;

internal static class TransportProfileChecks
{
    internal static async Task RunAsync(string address, int window)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !uri.IsLoopback ||
            uri.Scheme != "http" || window is not (0 or 65535 or 262144 or 1048576))
            throw new ArgumentException("Expected a loopback fixture and qualified window size.");

        const int length = 2 * 1024 * 1024;
        const int streams = 8;
        byte[] reference = new byte[64 * 1024];
        new Random(531).NextBytes(reference);
        using var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int i = 0; i < length / reference.Length; i++) expected.AppendData(reference);
        byte[] digest = expected.GetHashAndReset();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var http = new HttpTransport(new EngineOptions
        {
            DataDirectory = Path.GetTempPath(), AllowPrivateNetworks = true, Proxy = ProxyMode.Direct,
            MaxConnectionsPerHost = streams, Http2Experiment = window != 0,
            Http2InitialWindowBytes = window == 0 ? null : window
        });
        using var process = Process.GetCurrentProcess();
        await Fetch();
        process.Refresh();
        long baselinePrivate = process.PrivateMemorySize64, baselineWs = process.WorkingSet64;
        long peakPrivate = baselinePrivate, peakWs = baselineWs;
        TimeSpan cpu = process.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        var pending = Task.WhenAll(Enumerable.Range(0, streams).Select(_ => Fetch()));
        while (!pending.IsCompleted)
        {
            process.Refresh();
            peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
            peakWs = Math.Max(peakWs, process.WorkingSet64);
            await Task.WhenAny(pending, Task.Delay(10, deadline.Token));
            deadline.Token.ThrowIfCancellationRequested();
        }
        await pending;
        watch.Stop();
        process.Refresh();
        peakPrivate = Math.Max(peakPrivate, process.PrivateMemorySize64);
        peakWs = Math.Max(peakWs, process.WorkingSet64);
        Console.WriteLine($"TRANSPORT window={window} elapsedMs={watch.Elapsed.TotalMilliseconds:F2} bytes={streams * length} baselinePrivate={baselinePrivate} peakPrivate={peakPrivate} baselineWorkingSet={baselineWs} peakWorkingSet={peakWs} cpuMs={(process.TotalProcessorTime - cpu).TotalMilliseconds:F2} verified=true");

        async Task Fetch()
        {
            using var response = await http.SendAsync(uri, new RequestSpec(), deadline.Token);
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Version != (window == 0 ? HttpVersion.Version11 : HttpVersion.Version20))
                throw new InvalidOperationException($"Unexpected response: {response.StatusCode} HTTP/{response.Version}.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            byte[] buffer = new byte[64 * 1024];
            int total = 0, read;
            while ((read = await body.ReadAsync(buffer, deadline.Token)) != 0)
            {
                total += read;
                if (total > length) throw new InvalidDataException("Oversized fixture.");
                hash.AppendData(buffer.AsSpan(0, read));
            }
            if (total != length || !hash.GetHashAndReset().AsSpan().SequenceEqual(digest))
                throw new InvalidDataException("Transport fixture bytes changed.");
        }
    }
}
