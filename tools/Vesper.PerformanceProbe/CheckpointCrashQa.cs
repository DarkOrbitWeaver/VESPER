using System.Diagnostics;
using System.Security.Cryptography;
using Vesper.Engine;

// Opt-in Windows qualification only, never touches the daily database.
// Kill the exact child process during an actual two-row SQLite commit,
// then reopen the real JobStore and independently verify durable bytes.
internal static class CheckpointCrashQa
{
    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args is ["--checkpoint-crash-child", string directory, string mode, string boundary])
            {
                if (!OperatingSystem.IsWindows() || !Directory.Exists(directory)
                    || !Path.GetFileName(directory).StartsWith("vesper-checkpoint-crash-", StringComparison.Ordinal)
                    || Directory.EnumerateFileSystemEntries(directory).Any())
                    throw new InvalidOperationException("An empty, isolated checkpoint fixture is required.");
                bool envelope = mode == "envelope";
                int stop = boundary == "committed" ? -1 : 1;
                using var store = JobStore.Open(Path.Combine(directory, "fixture.db"), envelope);
                var rows = new List<(DownloadJob Job, long PreviousGeneration)>();
                for (int i = 0; i < 2; i++)
                {
                    byte[] data = Payload(i);
                    string partial = Path.Combine(directory, i + ".part");
                    var job = new DownloadJob
                    {
                        SourceUrl = "https://example.test/fixture-" + i,
                        FileName = i + ".bin", PartialPath = partial,
                        TotalBytes = data.Length, State = JobState.Downloading,
                        ExpectedSha256 = Convert.ToHexString(SHA256.HashData(data))
                    };
                    store.Save(job);
                    using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        file.Write(data);
                        file.Flush(flushToDisk: true);
                    }
                    var extents = new ExtentSet();
                    extents.Add(new ByteRange(0, data.Length));
                    rows.Add((job.CloneForCommit(extents, job.MediaState), job.Generation));
                }
                store.SaveCheckpointBatch(rows, written =>
                {
                    if (written != stop) return;
                    Console.WriteLine("BOUNDARY");
                    Console.Out.Flush();
                    Thread.Sleep(Timeout.Infinite);
                });
                throw new InvalidOperationException("Expected child to be interrupted at the boundary.");
            }
            if (args is not ["--checkpoint-crash-qa"] || !OperatingSystem.IsWindows())
                throw new InvalidOperationException("Use --checkpoint-crash-qa on Windows.");
            foreach (bool envelope in new[] { false, true })
            foreach (bool committed in new[] { false, true })
            {
                string root = Directory.CreateTempSubdirectory("vesper-checkpoint-crash-").FullName;
                try
                {
                    var start = new ProcessStartInfo(Environment.ProcessPath!)
                    {
                        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                        start.ArgumentList.Add(typeof(CheckpointCrashQa).Assembly.Location);
                    start.ArgumentList.Add("--checkpoint-crash-child");
                    start.ArgumentList.Add(root);
                    start.ArgumentList.Add(envelope ? "envelope" : "legacy");
                    start.ArgumentList.Add(committed ? "committed" : "first-row");
                    using var child = Process.Start(start) ?? throw new InvalidOperationException("No child process.");
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    Task<string> errors = child.StandardError.ReadToEndAsync();
                    try
                    {
                        string? marker = await child.StandardOutput.ReadLineAsync(deadline.Token);
                        if (marker != "BOUNDARY")
                            throw new InvalidOperationException("Child did not reach transaction boundary: " + await errors.WaitAsync(deadline.Token));
                        child.Kill();
                        await child.WaitForExitAsync(deadline.Token);
                    }
                    finally
                    {
                        if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                    }
                    using var store = JobStore.Open(Path.Combine(root, "fixture.db"));
                    var rows = store.LoadAll();
                    if (rows.Count != 2) throw new InvalidDataException("A durable row was lost.");
                    foreach (var row in rows)
                    {
                        int index = int.Parse(Path.GetFileNameWithoutExtension(row.FileName));
                        byte[] expected = Payload(index);
                        byte[] actual = File.ReadAllBytes(row.PartialPath);
                        if (!actual.AsSpan().SequenceEqual(expected)
                            || row.ExpectedSha256 != Convert.ToHexString(SHA256.HashData(actual))
                            || row.Generation != (committed ? 1 : 0)
                            || row.Extents.TotalBytes != (committed ? actual.Length : 0))
                            throw new InvalidDataException("Invalid recovered transaction or byte proof.");
                    }
                    Console.WriteLine($"PASS envelope={envelope} committed={committed} rows=2 exact=true");
                }
                finally { Directory.Delete(root, true); }
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static byte[] Payload(int index)
    {
        byte[] bytes = new byte[512 * 1024];
        new Random(211 + index).NextBytes(bytes);
        return bytes;
    }
}
