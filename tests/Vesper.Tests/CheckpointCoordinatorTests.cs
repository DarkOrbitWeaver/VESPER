using Microsoft.Data.Sqlite;
using Vesper.Engine;

namespace Vesper.Tests;

public sealed class CheckpointCoordinatorTests
{
    [Fact]
    public void Identity_and_HTTP_response_writes_preserve_unrelated_columns_and_reject_stale_rows()
    {
        string root = Directory.CreateTempSubdirectory("vesper-narrow-metadata-").FullName;
        try
        {
            string path = Path.Combine(root, "store.db");
            using var store = JobStore.Open(path);
            var job = new DownloadJob
            {
                SourceUrl = "https://example.test/fixture?secret=token",
                PartialPath = Path.Combine(root, "test.part"),
                FileName = "original.bin", State = JobState.Resolving,
                Generation = 4, ExpectedSha256 = new string('a', 64),
                Priority = JobPriority.High, SpeedLimitBytes = 123456,
                MediaState = "{\"cursor\":1}"
            };
            store.Save(job);
            using var raw = new SqliteConnection($"Data Source={path};Pooling=False");
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_unowned BEFORE UPDATE OF source_url, previous_urls,
                    expected_sha256, media_state, extents, committed_bytes, generation,
                    speed_limit, priority, partial_path, pending_final_path ON jobs
                BEGIN SELECT RAISE(ABORT, 'unexpected column'); END;
                """;
            command.ExecuteNonQuery();

            store.SavePartialIdentity(job, "identity-fixture");
            Assert.Throws<SqliteException>(() => store.SavePartialIdentity(job, "different"));
            job.PartialIdentity = "identity-fixture";
            DownloadJob staged = job.CopyForUiMutation();
            staged.State = JobState.Downloading;
            staged.FileName = "verified.bin";
            staged.TotalBytes = 1234;
            staged.FinalResourceIdentity = "resource-proof";
            staged.ETag = "\"etag\"";
            staged.Identity = IdentityLevel.StrongEtag;
            staged.AcceptsRanges = true;
            staged.LastModified = DateTimeOffset.UtcNow;
            staged.ContentType = "application/octet-stream";
            staged.Category = "Other";
            store.SaveHttpResponseMetadata(job, staged);
            DownloadJob loaded = Assert.Single(store.LoadAll());
            Assert.Equal(staged.State, loaded.State);
            Assert.Equal(staged.FileName, loaded.FileName);
            Assert.Equal(staged.TotalBytes, loaded.TotalBytes);
            Assert.Equal(staged.ETag, loaded.ETag);
            Assert.Equal(staged.LastModified, loaded.LastModified);
            Assert.Equal(staged.FinalResourceIdentity, loaded.FinalResourceIdentity);
            Assert.Equal(staged.Identity, loaded.Identity);
            Assert.True(loaded.AcceptsRanges);
            Assert.Equal(staged.ContentType, loaded.ContentType);
            Assert.Equal(staged.Category, loaded.Category);
            Assert.Equal(job.PartialIdentity, loaded.PartialIdentity);
            Assert.Equal(job.SourceUrl, loaded.SourceUrl);
            Assert.Equal(job.MediaState, loaded.MediaState);
            Assert.Equal(job.ExpectedSha256, loaded.ExpectedSha256);
            Assert.Equal(job.Priority, loaded.Priority);
            Assert.Equal(job.SpeedLimitBytes, loaded.SpeedLimitBytes);
            Assert.Equal(job.Generation, loaded.Generation);
            Assert.Empty(loaded.Extents.Ranges);
            Assert.Throws<SqliteException>(() => store.SaveHttpResponseMetadata(job, staged));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Grouped_checkpoint_failure_rolls_back_every_row_and_command_is_reusable()
    {
        string root = Directory.CreateTempSubdirectory("vesper-group-rollback-").FullName;
        try
        {
            string path = Path.Combine(root, "store.db");
            using var store = JobStore.Open(path);
            DownloadJob first = new() { SourceUrl = "https://example.test/a", State = JobState.Downloading };
            DownloadJob second = new() { SourceUrl = "https://example.test/b", State = JobState.Downloading };
            store.Save(first);
            store.Save(second);
            var extents = new ExtentSet();
            extents.Add(new ByteRange(0, 65536));
            DownloadJob a = first.CloneForCommit(extents.Clone(), first.MediaState);
            DownloadJob b = second.CloneForCommit(extents.Clone(), second.MediaState);
            using var raw = new SqliteConnection($"Data Source={path};Pooling=False");
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = $"""
                CREATE TRIGGER reject_second BEFORE UPDATE OF generation ON jobs
                WHEN NEW.id='{second.Id:D}'
                BEGIN SELECT RAISE(ABORT, 'reject checkpoint'); END;
                """;
            command.ExecuteNonQuery();
            Assert.Throws<SqliteException>(() => store.SaveCheckpointBatch([(a, 0), (b, 0)]));
            Assert.All(store.LoadAll(), row =>
            {
                Assert.Equal(0, row.Generation);
                Assert.True(row.Extents.IsEmpty);
            });
            // The same prepared command must also work outside the failed transaction.
            store.SaveCheckpoint(a, 0, mediaChanged: false);
            command.CommandText = "DROP TRIGGER reject_second";
            command.ExecuteNonQuery();
            var next = extents.Clone();
            next.Add(new ByteRange(65536, 131072));
            DownloadJob nextA = a.CloneForCommit(next, a.MediaState);
            store.SaveCheckpointBatch([(nextA, 1), (b, 0)]);
            var rows = store.LoadAll().ToDictionary(x => x.Id);
            Assert.Equal(2, rows[first.Id].Generation);
            Assert.Equal(131072, rows[first.Id].Extents.TotalBytes);
            Assert.Equal(1, rows[second.Id].Generation);
            Assert.Equal(65536, rows[second.Id].Extents.TotalBytes);
            Assert.Throws<SqliteException>(() => store.SaveCheckpointBatch([(a, 0), (b, 0)]));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Unused_coordinator_does_not_create_worker_threads()
    {
        using var coordinator = new CheckpointCoordinator(_ => throw new InvalidOperationException("Unexpected work"));
        Assert.False(coordinator.WorkersStarted);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coordinator.FlushAsync(Guid.NewGuid(), null!, cancel.Token));
        Assert.False(coordinator.WorkersStarted);
        coordinator.Dispose();
        Assert.False(coordinator.WorkersStarted);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            coordinator.CommitAsync(new DownloadJob(), new ExtentSet(), () => { }));
    }

    [Fact]
    public async Task Coordinator_drains_ready_requests_together_and_acks_only_after_callback()
    {
        using var started = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var sizes = new System.Collections.Concurrent.ConcurrentQueue<int>();
        using var coordinator = new CheckpointCoordinator(batch =>
        {
            sizes.Enqueue(batch.Count);
            if (sizes.Count == 1)
            {
                started.Set();
                if (!proceed.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            foreach (var request in batch)
            {
                request.Retire();
                request.Completion.TrySetResult(request.Job);
            }
        });
        Assert.False(coordinator.WorkersStarted);
        int retired = 0;
        Task<DownloadJob> Submit() => coordinator.CommitAsync(new DownloadJob(), new ExtentSet(),
            () => Interlocked.Increment(ref retired));
        Task<DownloadJob> first = Submit();
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(coordinator.WorkersStarted);
            Task<DownloadJob>[] more = Enumerable.Range(0, 8).Select(_ => Submit()).ToArray();
            Assert.False(first.IsCompleted);
            Assert.All(more, t => Assert.False(t.IsCompleted));
            Assert.Equal(0, Volatile.Read(ref retired));
            proceed.Set();
            await Task.WhenAll(more.Append(first)).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(new[] { 1, 8 }, sizes.ToArray());
            Assert.Equal(9, retired);
        }
        finally { proceed.Set(); }
    }

    [Theory]
    [InlineData("checkpoint.beforeFlush", false)]
    [InlineData("checkpoint.afterFlush", false)]
    [InlineData("checkpoint.afterCommit", false)]
    [InlineData("checkpoint.beforeFlush", true)]
    [InlineData("checkpoint.afterFlush", true)]
    [InlineData("checkpoint.afterCommit", true)]
    public async Task Grouped_checkpoint_boundary_recovers_exact_bytes(string point, bool envelope)
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var server = new FaultServer(3 * 1024 * 1024);
        await server.StartAsync();
        string root = Directory.CreateTempSubdirectory("vesper-group-crash-").FullName;
        try
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EngineOptions Options(Action<string>? failpoint = null) => new()
            {
                DataDirectory = Path.Combine(root, "data"),
                DefaultFolder = Path.Combine(root, "files"),
                AllowPrivateNetworks = true, MaxConnectionsPerJob = 1,
                CheckpointBytes = 128 * 1024,
                CheckpointInterval = TimeSpan.FromMilliseconds(100),
                EnableGroupedCheckpoints = true, EnableEnvelopeStorage = envelope,
                Failpoint = failpoint
            };

            Guid id;
            using (var engine = DownloadEngine.Start(Options(name =>
            {
                if (name != point) return;
                reached.TrySetResult();
                throw new FailpointCrash(point);
            })))
            {
                Assert.NotNull(engine.Checkpoints);
                AddResult added = engine.Add(new AddRequest(server.Url("/slow"), FileName: "crash.bin",
                    ExpectedSha256: Payloads.Sha256(server.V1)));
                Assert.True(added.Ok, added.Message);
                id = added.JobId;
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }

            using (var store = JobStore.Open(Path.Combine(root, "data", "vesper.db")))
            {
                DownloadJob saved = Assert.Single(store.LoadAll());
                Assert.NotEqual(JobState.Completed, saved.State);
                if (point == "checkpoint.afterCommit")
                    Assert.InRange(saved.Extents.TotalBytes, 1, server.V1.LongLength - 1);
                else
                    Assert.True(saved.Extents.IsEmpty);
                byte[] partial = await File.ReadAllBytesAsync(saved.PartialPath);
                foreach (var range in saved.Extents.Ranges)
                    Assert.True(partial.AsSpan((int)range.Start, (int)range.Length)
                        .SequenceEqual(server.V1.AsSpan((int)range.Start, (int)range.Length)));
            }
            using var reopened = DownloadEngine.Start(Options());
            Assert.NotNull(reopened.Checkpoints);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (true)
            {
                JobSnapshot state = reopened.Snapshot(id)!;
                if (state.State == JobState.Completed)
                {
                    Assert.True(state.Sha256Verified);
                    Assert.Equal(server.V1, await File.ReadAllBytesAsync(state.FinalPath!));
                    break;
                }
                Assert.False(state.State is JobState.Failed or JobState.NeedsAttention, state.Message);
                await Task.Delay(20, deadline.Token);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [WindowsFact]
    public async Task Grouped_checkpoint_lane_preserves_exact_outputs_and_pause_resume()
    {
        await using var server = new FaultServer(2 * 1024 * 1024);
        await server.StartAsync();
        string root = Directory.CreateTempSubdirectory("vesper-group-http-").FullName;
        try
        {
            var options = new EngineOptions
            {
                DataDirectory = Path.Combine(root, "data"),
                DefaultFolder = Path.Combine(root, "downloads"),
                AllowPrivateNetworks = true, MaxConcurrentJobs = 8, MaxJobsPerHost = 8,
                MaxConnectionsPerJob = 1, CheckpointBytes = 128 * 1024,
                CheckpointInterval = TimeSpan.FromMilliseconds(100), EnableGroupedCheckpoints = true
            };
            using var engine = DownloadEngine.Start(options);
            Assert.NotNull(engine.Checkpoints);
            var ids = new List<Guid>();
            for (int i = 0; i < 12; i++)
            {
                string route = $"/group-{i}";
                server.Extra[route] = server.V1;
                AddResult added = engine.Add(new AddRequest(server.Url(route), FileName: $"group-{i}.bin"));
                Assert.True(added.Ok, added.Message);
                ids.Add(added.JobId);
            }

            async Task<JobSnapshot> Wait(Guid id, Func<JobSnapshot, bool> condition)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (true)
                {
                    JobSnapshot snapshot = engine.Snapshot(id)!;
                    if (condition(snapshot)) return snapshot;
                    if (snapshot.State is JobState.Failed or JobState.NeedsAttention)
                        throw new InvalidOperationException(snapshot.Reason + ": " + snapshot.Message);
                    await Task.Delay(20, deadline.Token);
                }
            }

            foreach (var id in ids)
            {
                JobSnapshot done = await Wait(id, s => s.State == JobState.Completed);
                Assert.Equal(server.V1, await File.ReadAllBytesAsync(done.FinalPath!));
            }
            AddResult slow = engine.Add(new AddRequest(server.Url("/slow"), FileName: "resume.bin"));
            Assert.True(slow.Ok, slow.Message);
            await Wait(slow.JobId, s => s.CommittedBytes > 0);
            engine.Pause(slow.JobId);
            JobSnapshot paused = await Wait(slow.JobId, s => s.State == JobState.Paused);
            Assert.InRange(paused.CommittedBytes, 1, server.V1.LongLength - 1);
            using (var store = JobStore.Open(Path.Combine(options.DataDirectory, "vesper.db")))
            {
                DownloadJob saved = store.LoadAll().Single(j => j.Id == slow.JobId);
                Assert.Equal(paused.CommittedBytes, saved.Extents.TotalBytes);
                byte[] partial = await File.ReadAllBytesAsync(saved.PartialPath);
                foreach (var range in saved.Extents.Ranges)
                    Assert.True(partial.AsSpan((int)range.Start, (int)range.Length)
                        .SequenceEqual(server.V1.AsSpan((int)range.Start, (int)range.Length)));
            }
            engine.StartNow(slow.JobId);
            JobSnapshot resumed = await Wait(slow.JobId, s => s.State == JobState.Completed);
            Assert.Equal(server.V1, await File.ReadAllBytesAsync(resumed.FinalPath!));
        }
        finally { Directory.Delete(root, true); }
    }
}
