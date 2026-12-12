using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Vesper.Engine;

namespace Vesper.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    public void Development_trace_unifies_native_and_browser_events_and_is_off_by_default()
    {
        string root = Path.Combine(Path.GetTempPath(), "vesper-trace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "development-trace.jsonl");
            using var store = JobStore.Open(Path.Combine(root, "vesper.db"));
            store.LogEvent(null, "production-event", "not a development trace");
            Assert.False(File.Exists(path));
            store.EnableDevelopmentTrace("2.0.0-aaa.35");
            Guid c = Guid.NewGuid(), a = Guid.NewGuid(), e = Guid.NewGuid();
            var job = new DownloadJob { SourceUrl = "https://example.test/file?token=PRIVATE-TOKEN" };
            store.Save(job, "trace-fixture", c, a);
            store.LogBrowserEvent(e, c, a, job.Id, "media-failed", "Cookie: PRIVATE-COOKIE", DateTime.UtcNow,
                "butterfly-missing", "placement", "failure");
            store.LogBrowserEvent(e, c, a, job.Id, "media-failed", "duplicate", DateTime.UtcNow,
                "butterfly-missing", "placement", "failure");
            job.State = JobState.NeedsAttention;
            job.Reason = "media-validation";
            job.Message = "The media container was invalid.";
            job.RetryCount = 2;
            store.Save(job);
            store.Save(job);
            store.LogEvent(job.Id, "run-ended", "native failure", code: "media-validation", stage: "native-run",
                outcome: AcquisitionTimelineEvent.NativeOutcome(job.State));
            store.Dispose(); // drains the development writer before inspecting the file
            string text = File.ReadAllText(path);
            Assert.DoesNotContain("PRIVATE-TOKEN", text);
            Assert.DoesNotContain("PRIVATE-COOKIE", text);
            Assert.DoesNotContain("production-event", text);
            var rows = File.ReadLines(path).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            Assert.All(rows, row => Assert.False(row.GetProperty("trainingEligible").GetBoolean()));
            Assert.All(rows, row => Assert.Equal(2, row.GetProperty("schemaVersion").GetInt32()));
            Assert.Single(rows.Select(row => row.GetProperty("sessionId").GetGuid()).Distinct());
            Assert.Equal(Enumerable.Range(1, rows.Length).Select(i => (long)i), rows.Select(row => row.GetProperty("sequence").GetInt64()));
            var observations = rows.Select(row => row.GetProperty("observation")).ToArray();
            Assert.Single(observations, row => row.GetProperty("kind").GetString() == "media-failed");
            Assert.Single(observations, row => row.GetProperty("kind").GetString() == "job-state"
                && row.GetProperty("outcome").GetString() == "failure");
            Assert.Contains(observations, row => row.GetProperty("kind").GetString() == "native-acquisition"
                && row.GetProperty("caseId").GetGuid() == c && row.GetProperty("jobId").GetGuid() == job.Id);
            Assert.Contains(observations, row => row.GetProperty("kind").GetString() == "run-ended"
                && row.GetProperty("outcome").GetString() == "failure");
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Development_trace_rotates_without_retaining_unbounded_old_files()
    {
        string root = Path.Combine(Path.GetTempPath(), "vesper-trace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "development-trace.jsonl");
            for (int i = 0; i < 3; i++)
            {
                using var trace = new DevelopmentTraceWriter(path, "test", rotationBytes: 1);
                trace.Enqueue(new(null, null, null, null, DateTime.UtcNow.ToString("O"), "rotation", $"entry-{i}"));
            }
            Assert.Equal(2, Directory.GetFiles(root).Length);
            Assert.Contains("entry-2", File.ReadAllText(path));
            Assert.Contains("entry-1", File.ReadAllText(path + ".previous"));
            Assert.DoesNotContain("entry-0", File.ReadAllText(path + ".previous"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void New_job_is_linked_to_case_before_any_bridge_reply()
    {
        using var harness = new Harness();
        Guid c = Guid.NewGuid(), a = Guid.NewGuid();
        var result = harness.Engine.Add(new AddRequest("https://example.com/asset.bin",
            StartNow: false, InitiallyPaused: true, RequestId: "atomic-case-test", CaseId: c, AttemptId: a));
        Assert.True(result.Ok);
        harness.Restart();
        var row = Assert.Single(harness.Engine.ReadAcquisitionTimeline(c), e => e.Code == "job-created");
        Assert.Equal(result.JobId, row.JobId);
        Assert.Equal(a, row.AttemptId);
        Assert.Equal("admitted", row.Outcome);
        Assert.Equal(AddStatus.AlreadySubmitted, harness.Engine.Add(new AddRequest("https://example.com/asset.bin",
            StartNow: false, InitiallyPaused: true, RequestId: "atomic-case-test", CaseId: c, AttemptId: a)).Status);
        Assert.Single(harness.Engine.ReadAcquisitionTimeline(c), e => e.Code == "job-created");
    }

    [Fact]
    public void Native_receipts_survive_lost_browser_reply_and_deduplicate_replays()
    {
        Guid caseId = Guid.NewGuid(), attemptId = Guid.NewGuid(), job = Guid.NewGuid();
        string json = """
            {"v":2,"type":"media-selection-status","id":"native-receipt-1","caseId":"CASE","attemptId":"ATTEMPT"}
            """.Replace("CASE", caseId.ToString("D")).Replace("ATTEMPT", attemptId.ToString("D"));
        Assert.True(BridgeProtocol.TryParse(json, out var request, out string error), error);
        Assert.Equal(caseId, request.CaseId);
        Assert.Equal(attemptId, request.AttemptId);
        Assert.False(BridgeProtocol.TryParse(json.Replace(attemptId.ToString("D"), "SECRET"), out _, out _));
        Assert.False(BridgeProtocol.TryParse(json.Replace($",\"caseId\":\"{caseId:D}\"", ""), out _, out _));
        using var harness = new Harness();
        var receipt = BridgeResponse.Success(request.Id, results: [new BridgeResult("https://private.example/?SECRET", "started", job.ToString("D"), "private")]);
        harness.Engine.RecordBridgeAcquisition(request);
        harness.Engine.RecordBridgeAcquisition(request, receipt);
        harness.Restart();
        harness.Engine.RecordBridgeAcquisition(request);
        harness.Engine.RecordBridgeAcquisition(request, receipt);
        var rows = harness.Engine.ReadAcquisitionTimeline(caseId);
        Assert.Equal(2, rows.Count);
        var accepted = Assert.Single(rows, row => row.Outcome == "receipt");
        Assert.Equal(job, accepted.JobId);
        Assert.Equal(attemptId, accepted.AttemptId);
        Assert.All(rows, row => Assert.DoesNotContain("SECRET", row.Detail));
        harness.Engine.RecordBridgeAcquisition(request with { AttemptId = Guid.NewGuid() }, receipt);
        Assert.Equal(3, harness.Engine.ReadAcquisitionTimeline(caseId).Count);
    }

    [Theory]
    [InlineData("no-reusable-source", "formats", "failure", "source-evidence")]
    [InlineData("source-changed", "binding", "failure", "player-binding")]
    [InlineData("site-refused", "formats", "failure", "access")]
    [InlineData("hash-mismatch", "native-run", "failure", "integrity")]
    [InlineData("network", "native-run", "retry", "transport")]
    [InlineData("future-unknown-code", "native-run", "failure", "unknown")]
    [InlineData("copy-uncertain", "browser-copy", "uncertain", null)]
    [InlineData("copy-accepted", "browser-copy", "receipt", null)]
    public void Acquisition_failure_classes_do_not_invent_causes(string code, string stage, string outcome, string? expected)
    {
        var row = new AcquisitionTimelineEvent(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null,
            "2026-01-01", "acquisition", "untrusted detail", code, stage, outcome);
        Assert.Equal(expected, row.FailureClass);
    }


    [Fact]
    public void Acquisition_events_are_indexed_by_case_and_link_native_job_events_after_restart()
    {
        Guid caseId = Guid.NewGuid(), attempt = Guid.NewGuid(), job = Guid.NewGuid(), eventId = Guid.NewGuid();
        const string template = """
            {"v":2,"type":"browser-diagnostics","id":"diagnostics-flush","entries":[
              {"id":"EVENT","utc":1704067200000,"build":"test","kind":"acquisition","code":"native-accepted",
               "facts":{"caseId":"CASE","attempt":"ATTEMPT","job":"JOB","stage":"native-accept"}}]}
            """;
        string message = template.Replace("EVENT", eventId.ToString("D")).Replace("CASE", caseId.ToString("D"))
            .Replace("ATTEMPT", attempt.ToString("D")).Replace("JOB", job.ToString("D"));
        Assert.True(BridgeProtocol.TryParse(message, out var request, out string error), error);
        Assert.False(BridgeProtocol.TryParse(message.Replace(caseId.ToString("D"), "SECRET"), out _, out _));
        Assert.False(BridgeProtocol.TryParse(message.Replace($"\"caseId\":\"{caseId:D}\",", ""), out _, out _));
        using var harness = new Harness();
        Assert.True(harness.Engine.RecordBrowserDiagnostics(request.Diagnostics!));
        Assert.True(harness.Engine.RecordBrowserDiagnostics(request.Diagnostics!));
        harness.Restart();
        var row = Assert.Single(harness.Engine.ReadAcquisitionTimeline(caseId));
        Assert.Equal(eventId, row.EventId);
        Assert.Equal(caseId, row.CaseId);
        Assert.Equal(attempt, row.AttemptId);
        Assert.Equal(job, row.JobId);
        Assert.Equal("native-accepted", row.Code);
        Assert.Equal("native-accept", row.Stage);
        Assert.Equal("receipt", row.Outcome);
        Assert.Null(row.FailureClass);
        Assert.Empty(harness.Engine.ReadAcquisitionTimeline(Guid.NewGuid()));

        string root = Path.Combine(Path.GetTempPath(), "vesper-case-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using (var store = JobStore.Open(Path.Combine(root, "vesper.db")))
            {
                store.LogBrowserEvent(eventId, caseId, attempt, job, "acquisition", "accepted", DateTime.UtcNow);
                store.LogEvent(job, "run-ended", "verified native outcome", stage: "native-run", outcome: "completed");
                store.LogEvent(Guid.NewGuid(), "run-ended", "unrelated");
                store.LogBrowserEvent(Guid.NewGuid(), Guid.NewGuid(), attempt, job, "acquisition", "other case", DateTime.UtcNow);
            }
            using var reopened = JobStore.Open(Path.Combine(root, "vesper.db"));
            var timeline = reopened.ReadCaseEvents(caseId, 20);
            Assert.Equal(2, timeline.Count);
            Assert.Contains(timeline, e => e.Kind == "run-ended" && e.JobId == job && e.Outcome == "completed");
            Assert.DoesNotContain(timeline, e => e.Detail == "other case" || e.Detail == "unrelated");
        }
        finally { Directory.Delete(root, true); }
    }


    [Fact]
    public void Browser_failures_keep_the_original_build_and_time_without_duplicate_rows()
    {
        const string message = """
            {"v":2,"type":"browser-diagnostics","id":"diagnostics-flush",
             "entries":[{"id":"29414d50-bf70-4cb8-bdfa-f9be14bb3cbf","utc":1704067200000,
              "build":"2.0.0-aaa.7","kind":"media-failed","code":"site-refused",
              "page":"https://www.instagram.com/reel/*","resource":"https://cdn.test/*.mp4",
              "facts":{"stage":"formats","native":"site-refused","status":403,"bodyProof":"mse","observedLookups":"source-changed,site-refused","contentBuild":"2.0.0-aaa.30","objectKind":"MediaSourceHandle","witnessPaths":10,"retentionCause":"track-count+document-memory","postDeclarations":2,"boundPost":true,"directMatches":2,"dispatchMs":8,"probeMs":15,"acceptMs":42}}]}
            """;
        Assert.True(BridgeProtocol.TryParse(message, out var request, out string error), error);
        Assert.False(BridgeProtocol.TryParse(message.Replace("/reel/*", "/reel/*?token=SECRET"), out _, out _));
        Assert.False(BridgeProtocol.TryParse(message.Replace("\"bodyProof\"", "\"authorization\""), out _, out _));
        using var harness = new Harness();
        Assert.True(harness.Engine.RecordBrowserDiagnostics(request.Diagnostics!));
        Assert.True(harness.Engine.RecordBrowserDiagnostics(request.Diagnostics!));
        harness.Restart();

        string line = Assert.Single(harness.Engine.ReadLog(), line => line.Contains("media-failed", StringComparison.Ordinal));
        Assert.StartsWith("2024-01-01T00:00:00", line);
        Assert.Contains("2.0.0-aaa.7", line);
        Assert.Contains("\"status\":403", line);
        Assert.Contains("\"contentBuild\":\"2.0.0-aaa.30\"", line);
        Assert.Contains("\"witnessPaths\":10", line);
        Assert.Contains("\"directMatches\":2", line);
        using var persisted = JsonDocument.Parse(line[line.IndexOf('{')..]);
        var facts = persisted.RootElement.GetProperty("facts");
        Assert.Equal("track-count+document-memory", facts.GetProperty("retentionCause").GetString());
        Assert.Equal(2, facts.GetProperty("postDeclarations").GetInt32());
        Assert.True(facts.GetProperty("boundPost").GetBoolean());
    }

    [Fact]
    public void Scrub_redacts_urls_headers_assignments_and_profile_paths()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string raw = string.Join(Environment.NewLine,
            "request failed: https://user:URL-PASSWORD@media.example.test/video.mp4?token=URL-SECRET&signature=URL-SIGNATURE.",
            "Authorization: Bearer HEADER-SECRET",
            "Proxy-Authorization: Basic PROXY-SECRET",
            "Cookie: sessionid=COOKIE-SECRET; theme=green",
            "{\"Cookie\":\"JSON-COOKIE-SECRET\",\"Authorization\":\"JSON-AUTH-SECRET\"}",
            "api_key=ASSIGNMENT-SECRET",
            $"destination: {profile}\\Downloads\\private name.mp4");

        string scrubbed = Diagnostics.Scrub(raw);

        Assert.Contains("https://media.example.test/video.mp4?…", scrubbed);
        Assert.Contains("Authorization: [redacted]", scrubbed);
        Assert.Contains("Proxy-Authorization: [redacted]", scrubbed);
        Assert.Contains("Cookie: [redacted]", scrubbed);
        Assert.Contains("api_key=[redacted]", scrubbed);
        Assert.Contains("%USERPROFILE%\\Downloads\\private name.mp4", scrubbed);
        foreach (string secret in new[] { "URL-PASSWORD", "URL-SECRET", "URL-SIGNATURE", "HEADER-SECRET", "PROXY-SECRET", "COOKIE-SECRET", "JSON-COOKIE-SECRET", "JSON-AUTH-SECRET", "ASSIGNMENT-SECRET", profile })
            Assert.DoesNotContain(secret, scrubbed, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExportBundle_contains_only_the_reviewable_diagnostics_entries()
    {
        string root = Path.Combine(Path.GetTempPath(), "vesper-diagnostics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var harness = new Harness();
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            harness.Engine.Log(null, "diagnostic", $"Request failed for https://media.example.test/file.mp4?access_token=BUNDLE-SECRET; path={profile}\\Downloads\\private.mp4");
            Guid caseId = Guid.NewGuid();
            const string message = """
                {"v":2,"type":"browser-diagnostics","id":"diagnostics-flush","entries":[
                  {"id":"29414d50-bf70-4cb8-bdfa-f9be14bb3cbf","utc":1704067200000,"build":"test",
                   "kind":"acquisition","code":"resolution-returned","facts":{"caseId":"CASE","stage":"media-options"}}]}
                """;
            Assert.True(BridgeProtocol.TryParse(message.Replace("CASE", caseId.ToString("D")), out var request, out string error), error);
            Assert.True(harness.Engine.RecordBrowserDiagnostics(request.Diagnostics!));
            string target = Path.Combine(root, "support.zip");

            Diagnostics.ExportBundle(harness.Engine, target, "1.0-test");

            using var file = File.OpenRead(target);
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            Assert.Equal(["acquisition-events.json", "contents.txt", "events.txt", "system.txt"], archive.Entries.Select(entry => entry.FullName).OrderBy(name => name));
            string system = ReadEntry(archive, "system.txt");
            string events = ReadEntry(archive, "events.txt");
            string contents = ReadEntry(archive, "contents.txt");
            string acquisition = ReadEntry(archive, "acquisition-events.json");
            Assert.Contains("\"schemaVersion\":2", acquisition);
            Assert.Contains("\"cases\":", acquisition);
            Assert.Contains(caseId.ToString("D"), acquisition);
            Assert.Contains("resolution-returned", acquisition);
            Assert.DoesNotContain("BUNDLE-SECRET", acquisition);
            Assert.Contains("VESPER version: 1.0-test", system);
            Assert.Contains("Exported UTC:", system);
            Assert.Contains("https://media.example.test/file.mp4?…", events);
            Assert.Contains("%USERPROFILE%\\Downloads\\private.mp4", events);
            Assert.DoesNotContain("BUNDLE-SECRET", events);
            Assert.DoesNotContain(profile, events, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("cookies", contents);
            Assert.Contains("review before sharing", contents);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ExportBundle_keeps_the_previous_archive_if_replacement_fails()
    {
        string root = Path.Combine(Path.GetTempPath(), "vesper-diagnostics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var harness = new Harness();
            string target = Path.Combine(root, "support.zip");
            using (var locked = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                locked.Write(Encoding.UTF8.GetBytes("previous archive"));
                locked.Flush(flushToDisk: true);
                Exception failure = Assert.ThrowsAny<Exception>(() => Diagnostics.ExportBundle(harness.Engine, target, "1.0-test"));
                Assert.True(failure is IOException or UnauthorizedAccessException);
            }

            Assert.Equal("previous archive", File.ReadAllText(target));
            Assert.Single(Directory.GetFiles(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string ReadEntry(ZipArchive archive, string name)
    {
        ZipArchiveEntry entry = Assert.Single(archive.Entries, item => item.FullName == name);
        using StreamReader reader = new(entry.Open());
        return reader.ReadToEnd();
    }
}
