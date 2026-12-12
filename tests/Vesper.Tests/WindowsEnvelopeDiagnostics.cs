using System.Diagnostics;
using System.Text.Json;
using Vesper.Engine;
using Xunit.Abstractions;

namespace Vesper.Tests;

[Collection("Process handle checks")]
public sealed class WindowsEnvelopeDiagnostics(ITestOutputHelper output)
{
    public sealed class DiagnosticFactAttribute : FactAttribute
    {
        public DiagnosticFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("VESPER_ENVELOPE_DIAGNOSTICS") != "1")
                Skip = "Opt-in isolated Windows envelope diagnostic.";
        }
    }

    [DiagnosticFact]
    public void Protected_store_load_and_cursor_save()
    {
        const int rows = 128;
        for (int pair = 0; pair <= 3; pair++)
        foreach (bool envelope in pair % 2 == 0 ? new[] { false, true } : new[] { true, false })
        {
            string root = Directory.CreateTempSubdirectory("vesper-envelope-perf-").FullName;
            try
            {
                string path = Path.Combine(root, "store.db");
                using (var original = JobStore.Open(path))
                {
                    for (int i = 0; i < rows; i++)
                    {
                        string url = $"https://example.test/media/{i}?signature=fixture-{i}";
                        original.Save(new DownloadJob
                        {
                            Kind = JobKind.Merge, State = JobState.Paused,
                            SourceUrl = url, PreviousUrls = url + "-old", Referer = url + "-ref",
                            OriginalPageUrl = url + "-page", MediaThumbnailUrl = url + "-thumb",
                            MediaPlanJson = JsonSerializer.Serialize(new { Url = url, Padding = new string('p', 8192) }),
                            MediaMetadataJson = JsonSerializer.Serialize(new { Title = $"Fixture {i}", Url = url }),
                            MediaState = "{\"cursor\":0}"
                        });
                    }
                }
                double migrationMs = 0;
                if (envelope)
                {
                    long start = Stopwatch.GetTimestamp();
                    using (JobStore.Open(path, enableEnvelope: true)) { }
                    migrationMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }

                long begin = Stopwatch.GetTimestamp();
                double loadMs, saveMs;
                using (var store = JobStore.Open(path))
                {
                    var jobs = store.LoadAll();
                    loadMs = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                    Assert.Equal(rows, jobs.Count);
                    begin = Stopwatch.GetTimestamp();
                    // Same objects and immutable field references are reused,
                    // allowing the existing DPAPI cache to work normally.
                    for (int pass = 1; pass <= 2; pass++)
                    foreach (var job in jobs)
                    {
                        job.MediaState = "{\"cursor\":" + pass + "}";
                        store.Save(job);
                    }
                    saveMs = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
                }
                using (var verified = JobStore.Open(path))
                {
                    var jobs = verified.LoadAll();
                    Assert.Equal(rows, jobs.Count);
                    Assert.All(jobs, job =>
                    {
                        Assert.Equal("{\"cursor\":2}", job.MediaState);
                        Assert.EndsWith("-old", job.PreviousUrls);
                        Assert.Contains(job.SourceUrl, job.MediaPlanJson);
                        Assert.Equal(job.SourceUrl + "-thumb", job.MediaThumbnailUrl);
                    });
                }
                output.WriteLine("ENVELOPE " + JsonSerializer.Serialize(new
                {
                    pair, warmup = pair == 0, envelope, rows, migrationMs, loadMs, saveMs, verified = true
                }));
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
