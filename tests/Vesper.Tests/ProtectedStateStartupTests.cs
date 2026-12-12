using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Vesper.Engine;

namespace Vesper.Tests;

public sealed class ProtectedStateStartupTests
{
    [WindowsFact]
    public async Task Deferred_paused_job_keeps_duplicate_detection_and_resumes_the_exact_file()
    {
        await using var server = new FaultServer(128 * 1024);
        await server.StartAsync();
        using var h = new Harness();
        string address = server.Url("/file") + "?signature=a%2Fb&part=1";
        var added = h.Engine.Add(new AddRequest(address, FileName: "signed.bin", InitiallyPaused: true));
        Assert.True(added.Ok, added.Message);

        h.Restart();
        Assert.True(h.Engine.Snapshot(added.JobId)!.SourceNeedsLoading);
        h.Engine.SetPriority(added.JobId, JobPriority.High);
        Assert.True(h.Engine.Snapshot(added.JobId)!.SourceNeedsLoading);
        h.Restart();
        Assert.True(h.Engine.Snapshot(added.JobId)!.SourceNeedsLoading);
        var duplicate = h.Engine.Add(new AddRequest(address + "#ignored"));
        Assert.Equal(AddStatus.Duplicate, duplicate.Status);
        Assert.Equal(added.JobId, duplicate.JobId);
        Assert.Equal(address, h.Engine.Snapshot(added.JobId)!.SourceUrl);

        h.Engine.Resume(added.JobId);
        var result = await h.WaitForStateAsync(added.JobId, JobState.Completed);
        Assert.Equal(server.V1, await File.ReadAllBytesAsync(result.FinalPath!));
    }

    [WindowsFact]
    public void Legacy_urls_are_validated_before_they_can_be_deferred()
    {
        using var h = new Harness();
        var added = h.Engine.Add(new AddRequest("https://example.com/legacy.zip", InitiallyPaused: true));
        Assert.True(added.Ok, added.Message);
        h.Engine.Dispose();
        string db = Path.Combine(h.Data, "vesper.db");
        using (var connection = new SqliteConnection($"Data Source={db};Pooling=False"))
        {
            connection.Open();
            using var clear = connection.CreateCommand();
            clear.CommandText = "DELETE FROM job_source_lookup; DELETE FROM source_lookup_key;";
            clear.ExecuteNonQuery();
        }
        using (var store = JobStore.Open(db))
        {
            var legacy = Assert.Single(store.LoadAll(deferHistory: true));
            Assert.Null(legacy.DeferredSource);
            Assert.Equal("https://example.com/legacy.zip", legacy.SourceUrl);
        }
        h.Restart();
        Assert.True(h.Engine.Snapshot(added.JobId)!.SourceNeedsLoading);
    }

    [WindowsFact]
    public void Existing_lookup_key_can_be_read_while_another_connection_holds_the_writer_lock()
    {
        using var h = new Harness();
        h.Engine.Dispose();
        string path = Path.Combine(h.Data, "vesper.db");
        const string url = "https://example.com/lookup-test";
        Guid expected;
        using (var original = JobStore.Open(path))
            expected = original.SourceKey(url);
        using var reopened = JobStore.Open(path);
        using var writer = new SqliteConnection($"Data Source={path};Pooling=False");
        writer.Open();
        using var tx = writer.BeginTransaction(deferred: false);
        // WAL readers must remain usable while an independent writer owns the write lock.
        Assert.Equal(expected, reopened.SourceKey(url));
    }

    [WindowsFact]
    public void Paused_jobs_with_recovery_state_stay_eager()
    {
        using var h = new Harness();
        h.Engine.Dispose();
        using var store = JobStore.Open(Path.Combine(h.Data, "vesper.db"));
        store.Save(new DownloadJob
        {
            SourceUrl = "https://example.com/partial.zip", State = JobState.Paused, Generation = 1
        });
        store.Save(new DownloadJob
        {
            SourceUrl = "https://example.com/owned.zip", State = JobState.Paused,
            BrowserProof = new BrowserTransferProof(1024, "\"owned\"", null)
        });
        Assert.All(store.LoadAll(deferHistory: true), job => Assert.Null(job.DeferredSource));
    }

    [WindowsTheory]
    [InlineData("vesper-dpapi:1:not valid base64!", "malformed", JobState.Queued)]
    [InlineData("vesper-dpapi:1:AQIDBAUGBwg=", "Windows could not", JobState.Queued)]
    [InlineData("vesper-dpapi:1:not valid base64!", "malformed", JobState.Paused)]
    public void Invalid_dpapi_state_surfaces_without_replacing_the_database(string badState, string errorFragment, JobState state)
    {
        string directory = Path.Combine(Path.GetTempPath(), "vesper-dpapi-startup-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "vesper.db");
        Directory.CreateDirectory(directory);
        try
        {
            using (JobStore store = JobStore.Open(path))
            {
                store.Save(new DownloadJob
                {
                    SourceUrl = "https://example.com/file.zip",
                    State = state,
                    FileName = "file.zip",
                    DestinationFolder = directory,
                    PartialPath = Path.Combine(directory, "file.zip.vpart")
                });
            }

            using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE jobs SET source_url = $state";
                command.Parameters.AddWithValue("$state", badState);
                command.ExecuteNonQuery();
                command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                command.ExecuteNonQuery();
            }

            string originalHash = Hash(path);
            var options = new EngineOptions { DataDirectory = directory, DefaultFolder = directory };

            CryptographicException error = Assert.Throws<CryptographicException>(() => DownloadEngine.Start(options));

            Assert.Contains(errorFragment, error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(originalHash, Hash(path));
            Assert.Empty(Directory.GetFiles(directory, "*.corrupt-*"));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
