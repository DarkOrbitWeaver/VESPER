using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Vesper.Engine;

namespace Vesper.Tests;

public sealed class ProtectedEnvelopeTests
{
    [Fact]
    public void Envelopes_bind_the_job_field_and_key_and_reject_modified_ciphertext()
    {
        var envelope = new ProtectedEnvelope(RandomNumberGenerator.GetBytes(32));
        var other = new ProtectedEnvelope(RandomNumberGenerator.GetBytes(32));
        Guid id = Guid.NewGuid(), different = Guid.NewGuid();
        string value = "https://example.test/é?token=private";
        string stored = envelope.Protect(value, id, ProtectedField.Source)!;
        Assert.StartsWith(ProtectedEnvelope.Prefix, stored);
        Assert.DoesNotContain("private", stored);
        Assert.Same(stored, envelope.Protect(value, id, ProtectedField.Source));
        Assert.Equal(value, envelope.Unprotect(stored, id, ProtectedField.Source));
        Assert.ThrowsAny<CryptographicException>(() => envelope.Unprotect(stored, different, ProtectedField.Source));
        Assert.ThrowsAny<CryptographicException>(() => envelope.Unprotect(stored, id, ProtectedField.Referer));
        Assert.ThrowsAny<CryptographicException>(() => other.Unprotect(stored, id, ProtectedField.Source));
        string sibling = envelope.Protect(value, different, ProtectedField.Source)!;
        Assert.NotEqual(stored, sibling);
        Assert.Equal(value, envelope.Unprotect(sibling, different, ProtectedField.Source));
        byte[] frame = Convert.FromBase64String(stored[ProtectedEnvelope.Prefix.Length..]);
        foreach (int index in new[] { 0, 12, 28, frame.Length - 1 })
        {
            frame[index] ^= 0x01;
            Assert.ThrowsAny<CryptographicException>(() => envelope.Unprotect(
                ProtectedEnvelope.Prefix + Convert.ToBase64String(frame), id, ProtectedField.Source));
            frame[index] ^= 0x01;
        }
        Assert.Throws<CryptographicException>(() => envelope.Unprotect("plaintext", id, ProtectedField.Source));
        Assert.Throws<CryptographicException>(() => envelope.Unprotect(ProtectedEnvelope.Prefix + "bad!", id, ProtectedField.Source));
        Assert.Throws<CryptographicException>(() => ProtectedMediaState.Unprotect(stored));
        Assert.Null(envelope.Unprotect(null, id, ProtectedField.Source));
        Assert.Equal("", envelope.Unprotect("", id, ProtectedField.Source));
    }

    [WindowsFact]
    public async Task Engine_upgrade_preserves_lazy_duplicate_detection_and_durable_resume()
    {
        await using var server = new FaultServer(4 * 1024 * 1024);
        await server.StartAsync();
        using var h = new Harness();
        string url = server.Url("/slow") + "?signature=a%2Fb";
        var added = h.Engine.Add(new AddRequest(url, FileName: "envelope-resume.bin",
            ExpectedSha256: Payloads.Sha256(server.V1), InitiallyPaused: true));
        Assert.True(added.Ok, added.Message);
        h.Restart(tweak: options => options.EnableEnvelopeStorage = true);
        h.Restart(); // Existing v15 must reopen without the opt-in flag.
        JobSnapshot snapshot = h.Engine.Snapshot(added.JobId)!;
        Assert.True(snapshot.SourceNeedsLoading);
        Assert.Equal(AddStatus.Duplicate, h.Engine.Add(new AddRequest(url + "#ignored")).Status);
        h.Engine.Resume(added.JobId);
        await h.WaitAsync(added.JobId, s => s.State == JobState.Downloading && s.CommittedBytes > 0);
        h.Engine.Pause(added.JobId);
        JobSnapshot paused = await h.WaitForStateAsync(added.JobId, JobState.Paused);
        Assert.InRange(paused.CommittedBytes, 1, server.V1.LongLength - 1);
        h.Restart();
        Assert.Equal(paused.CommittedBytes, h.Engine.Snapshot(added.JobId)!.CommittedBytes);
        h.Engine.Resume(added.JobId);
        JobSnapshot done = await h.WaitForStateAsync(added.JobId, JobState.Completed, 45);
        Assert.True(done.Sha256Verified);
        Assert.Equal(server.V1, await File.ReadAllBytesAsync(done.FinalPath!));
        Assert.Equal(url, snapshot.SourceUrl);
        Assert.Equal(JobStore.EnvelopeSchemaVersion, Version(Path.Combine(h.Data, "vesper.db")));
    }

    [WindowsFact]
    public void Explicit_migration_preserves_all_fields_backup_and_lazy_source_lifetime()
    {
        string folder = Directory.CreateTempSubdirectory("vesper-envelope-").FullName;
        try
        {
            string path = Path.Combine(folder, "store.db");
            var media = new DownloadJob
            {
                Kind = JobKind.Merge, State = JobState.Paused,
                SourceUrl = "https://example.test/video?signature=secret",
                PreviousUrls = "https://example.test/old?signature=secret",
                Referer = "https://example.test/ref?signature=secret",
                MediaState = "{\"cursor\":0}", MediaPlanJson = "{\"plan\":1}",
                MediaMetadataJson = "{\"metadata\":1}",
                OriginalPageUrl = "https://example.test/page", MediaThumbnailUrl = "https://example.test/thumb"
            };
            var paused = new DownloadJob { SourceUrl = "https://example.test/paused?signature=secret", State = JobState.Paused };
            using (var original = JobStore.Open(path))
            {
                original.Save(media);
                original.Save(paused);
                Assert.Equal(JobStore.SchemaVersion, Version(path));
            }
            // A legacy plaintext field is valid in v14 and must also migrate.
            Raw(path, "UPDATE jobs SET referer=$value WHERE id=$id", media.Referer!, media.Id);
            using (var candidate = JobStore.Open(path, enableEnvelope: true))
            {
                Assert.Equal(JobStore.EnvelopeSchemaVersion, Version(path));
                var rows = candidate.LoadAll(deferHistory: true).ToDictionary(j => j.Id);
                DownloadJob restored = rows[media.Id];
                Assert.Equal(media.SourceUrl, restored.SourceUrl);
                Assert.Equal(media.PreviousUrls, restored.PreviousUrls);
                Assert.Equal(media.Referer, restored.Referer);
                Assert.Equal(media.MediaState, restored.MediaState);
                Assert.Equal(media.MediaPlanJson, restored.MediaPlanJson);
                Assert.Equal(media.MediaMetadataJson, restored.MediaMetadataJson);
                Assert.Equal(media.OriginalPageUrl, restored.OriginalPageUrl);
                Assert.Equal(media.MediaThumbnailUrl, restored.MediaThumbnailUrl);
                var extent = new ExtentSet();
                extent.Add(new ByteRange(0, 16));
                var next = restored.CloneForCommit(extent, "{\"cursor\":16}");
                candidate.SaveCheckpoint(next, restored.Generation, mediaChanged: true);
            }
            string backup = path + ".bak-v14";
            Assert.True(File.Exists(backup));
            using (var previous = JobStore.Open(backup))
            {
                Assert.Equal(JobStore.SchemaVersion, Version(backup));
                Assert.Equal(media.MediaState, previous.LoadAll().Single(j => j.Id == media.Id).MediaState);
            }
            using (var connection = Connect(path))
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT source_url,previous_urls,referer,media_state,media_plan_json,media_metadata_json,original_page_url,media_thumbnail_url FROM jobs WHERE id=$id";
                cmd.Parameters.AddWithValue("$id", media.Id.ToString("D"));
                using var reader = cmd.ExecuteReader();
                Assert.True(reader.Read());
                for (int i = 0; i < 8; i++) Assert.StartsWith(ProtectedEnvelope.Prefix, reader.GetString(i));
            }
            DownloadJob lazy;
            using (var reopened = JobStore.Open(path))
            {
                Assert.Equal(JobStore.EnvelopeSchemaVersion, Version(path));
                var rows = reopened.LoadAll(deferHistory: true).ToDictionary(j => j.Id);
                Assert.Equal("{\"cursor\":16}", rows[media.Id].MediaState);
                Assert.Equal(16, rows[media.Id].Extents.TotalBytes);
                lazy = rows[paused.Id];
                Assert.NotNull(lazy.DeferredSource);
                Assert.False(lazy.DeferredSource!.IsValueCreated);
                lazy.Priority = JobPriority.High;
                reopened.Save(lazy);
                Assert.False(lazy.DeferredSource.IsValueCreated);
            }
            Assert.Equal(paused.SourceUrl, lazy.SourceUrl);
            Assert.Equal(JobStore.EnvelopeSchemaVersion, Version(path));
        }
        finally { Directory.Delete(folder, true); }
    }

    [WindowsFact]
    public void Missing_or_replaced_envelope_key_fails_without_regenerating()
    {
        string folder = Directory.CreateTempSubdirectory("vesper-envelope-key-").FullName;
        try
        {
            string path = Path.Combine(folder, "store.db");
            using (var store = JobStore.Open(path, enableEnvelope: true))
                store.Save(new DownloadJob { SourceUrl = "https://example.test/file" });
            byte[] alternate = RandomNumberGenerator.GetBytes(32);
            try
            {
                Raw(path, "UPDATE database_envelope_key SET wrapped_key=$value", ProtectedMediaState.WrapEnvelopeKey(alternate));
            }
            finally { CryptographicOperations.ZeroMemory(alternate); }
            Assert.ThrowsAny<CryptographicException>(() => JobStore.Open(path));
            Raw(path, "DELETE FROM database_envelope_key");
            Assert.ThrowsAny<CryptographicException>(() => JobStore.Open(path, enableEnvelope: true));
            using var raw = Connect(path);
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM database_envelope_key";
            Assert.Equal(0L, cmd.ExecuteScalar());
            Assert.Equal(JobStore.EnvelopeSchemaVersion, Version(path));
            Assert.Empty(Directory.GetFiles(folder, "*.corrupt-*"));
        }
        finally { Directory.Delete(folder, true); }
    }

    [WindowsFact]
    public void Failed_migration_rolls_back_the_key_schema_and_prior_rows()
    {
        string folder = Directory.CreateTempSubdirectory("vesper-envelope-rollback-").FullName;
        try
        {
            string path = Path.Combine(folder, "store.db");
            var first = new DownloadJob { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), SourceUrl = "https://example.test/a" };
            var second = new DownloadJob { Id = Guid.Parse("00000000-0000-0000-0000-000000000002"), SourceUrl = "https://example.test/b" };
            using (var store = JobStore.Open(path)) { store.Save(first); store.Save(second); }
            Raw(path, "UPDATE jobs SET media_state=$value WHERE id=$id", "vesper-dpapi:1:not valid base64!", second.Id);
            Assert.ThrowsAny<CryptographicException>(() => JobStore.Open(path, enableEnvelope: true));
            Assert.Equal(JobStore.SchemaVersion, Version(path));
            using (var connection = Connect(path))
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='database_envelope_key'";
                Assert.Equal(0L, cmd.ExecuteScalar());
                cmd.CommandText = "SELECT source_url FROM jobs WHERE id=$id";
                cmd.Parameters.AddWithValue("$id", first.Id.ToString("D"));
                Assert.StartsWith("vesper-dpapi:1:", (string)cmd.ExecuteScalar()!);
            }
            Raw(path, "UPDATE jobs SET media_state=NULL WHERE id=$id", id: second.Id);
            using var upgraded = JobStore.Open(path, enableEnvelope: true);
            Assert.Equal(2, upgraded.LoadAll().Count);
        }
        finally { Directory.Delete(folder, true); }
    }

    [WindowsFact]
    public void Database_rejects_cross_field_and_plaintext_substitution_after_migration()
    {
        string folder = Directory.CreateTempSubdirectory("vesper-envelope-field-").FullName;
        try
        {
            string path = Path.Combine(folder, "store.db");
            var job = new DownloadJob { SourceUrl = "https://example.test/a", Referer = "https://example.test/ref" };
            using (var store = JobStore.Open(path, enableEnvelope: true)) store.Save(job);
            Raw(path, "UPDATE jobs SET referer=source_url");
            using (var store = JobStore.Open(path))
                Assert.ThrowsAny<CryptographicException>(() => store.LoadAll());
            Raw(path, "UPDATE jobs SET referer=$value", "https://example.test/forged");
            using (var store = JobStore.Open(path))
                Assert.ThrowsAny<CryptographicException>(() => store.LoadAll());
            Assert.Empty(Directory.GetFiles(folder, "*.corrupt-*"));
        }
        finally { Directory.Delete(folder, true); }
    }

    private static SqliteConnection Connect(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        return connection;
    }

    private static int Version(string path)
    {
        using var connection = Connect(path);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static void Raw(string path, string sql, string? value = null, Guid? id = null)
    {
        using var connection = Connect(path);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        if (value is not null) cmd.Parameters.AddWithValue("$value", value);
        if (id is not null) cmd.Parameters.AddWithValue("$id", id.Value.ToString("D"));
        cmd.ExecuteNonQuery();
    }
}
