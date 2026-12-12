using System.Diagnostics;
using System.Text.Json;
using Vesper.Engine;

if (args.Length > 0 && args[0].StartsWith("--checkpoint-crash-", StringComparison.Ordinal))
    return await CheckpointCrashQa.RunAsync(args);

// Benchmark adapter only. No desktop or native registration. Refuse non-loopback URLs
// and require an empty, caller-owned trial directory; never use the installed profile.
if (args.Length != 5 || !Uri.TryCreate(args[0], UriKind.Absolute, out var url)
    || url.Scheme != "http" || url.Host != "127.0.0.1"
    || !int.TryParse(args[3], out int connections) || connections is < 1 or > 8
    || args[4].Length != 64 || !args[4].All(Uri.IsHexDigit))
{
    Console.Error.WriteLine("usage: Vesper.PerformanceProbe LOOPBACK_URL TRIAL_DIRECTORY OUTPUT_NAME CONNECTIONS SHA256");
    return 2;
}

string root = Path.GetFullPath(args[1]);
if (!Directory.Exists(root) || Path.GetFileName(args[2]) != args[2]
    || args[2] is "." or ".." || Directory.EnumerateFileSystemEntries(root).Any())
{
    Console.Error.WriteLine("An empty trial directory and a simple output filename are required.");
    return 2;
}

long begin = Stopwatch.GetTimestamp();
using var engine = DownloadEngine.Start(new EngineOptions
{
    DataDirectory = Path.Combine(root, "data"),
    DefaultFolder = Path.Combine(root, "files"),
    AllowPrivateNetworks = true,
    MaxConcurrentJobs = 1,
    MaxConnectionsPerJob = connections,
    EnableEarlyRangeRamp = Environment.GetEnvironmentVariable("VESPER_PROBE_EARLY_RANGE") == "1",
    EnableBoundedRangeScheduler = Environment.GetEnvironmentVariable("VESPER_PROBE_BOUNDED_RANGES") == "1",
    EnableBufferedRangeWrites = Environment.GetEnvironmentVariable("VESPER_PROBE_BUFFERED_WRITES") == "1",
    SkipRedundantCompletionSave = Environment.GetEnvironmentVariable("VESPER_PROBE_REDUNDANT_SAVE") != "1"
});
double startupMs = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
var completion = new TaskCompletionSource<JobSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
int sampledConnections = 0;
long submit = Stopwatch.GetTimestamp();
engine.JobChanged += Observe;
engine.Progress += snapshots => { foreach (var snapshot in snapshots) Observe(snapshot); };
void Observe(JobSnapshot snapshot)
{
    int old;
    do
    {
        old = Volatile.Read(ref sampledConnections);
        if (snapshot.Connections <= old) break;
    } while (Interlocked.CompareExchange(ref sampledConnections, snapshot.Connections, old) != old);
    if (snapshot.State == JobState.Completed || JobStates.NeedsUser(snapshot.State))
        completion.TrySetResult(snapshot);
}
AddResult result = engine.Add(new AddRequest(url.AbsoluteUri, FileName: args[2], ExpectedSha256: args[4]));
double admissionMs = Stopwatch.GetElapsedTime(submit).TotalMilliseconds;
if (!result.Ok) { Console.Error.WriteLine(result.Message); return 1; }
JobSnapshot done = await completion.Task.WaitAsync(TimeSpan.FromSeconds(110));
double completionMs = Stopwatch.GetElapsedTime(submit).TotalMilliseconds;
using var process = Process.GetCurrentProcess();
Console.WriteLine(JsonSerializer.Serialize(new
{
    startupMs, admissionMs, completionMs, sampledConnections,
    state = done.State.ToString(), done.Reason, done.FinalPath,
    done.Sha256Verified, processCpuMs = process.TotalProcessorTime.TotalMilliseconds,
    privateBytes = process.PrivateMemorySize64, workingSetBytes = process.WorkingSet64,
    peakWorkingSetBytes = process.PeakWorkingSet64
}));
return done.State == JobState.Completed && done.Sha256Verified ? 0 : 1;
