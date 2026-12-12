using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vesper.Engine;

namespace Vesper.Tests;

public sealed class MediaProvenanceTests
{
    [Fact]
    public void Media_source_and_quality_survive_database_restart_without_credentials()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vesper-media-metadata-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "jobs.db");
        Guid id = Guid.NewGuid();
        DateTimeOffset expiry = new(2027, 4, 11, 10, 30, 0, TimeSpan.Zero);
        try
        {
            using (var store = JobStore.Open(path))
            {
                var job = new DownloadJob
                {
                    Id = id, SourceUrl = "https://cdn.example.com/temporary.mp4?token=private",
                    FileName = "video.mp4", DestinationFolder = dir,
                    PartialPath = Path.Combine(dir, "video.vpart"),
                    OriginalPageUrl = "https://www.youtube.com/watch?v=EK3tCffac5k",
                    MediaProvider = "youtube", MediaId = "EK3tCffac5k",
                    MediaQuality = "1080p · MP4", MediaThumbnailUrl = "https://i.ytimg.com/vi/EK3tCffac5k/hqdefault.jpg",
                    MediaExpiresAt = expiry,
                    MediaMetadataJson = "{\"Title\":\"Song\",\"Artist\":\"Band\",\"Album\":\"Record\"}"
                };
                store.Save(job);
            }
            using (var reopened = JobStore.Open(path))
            {
                DownloadJob stored = Assert.Single(reopened.LoadAll());
                Assert.Equal(id, stored.Id);
                Assert.Equal("https://www.youtube.com/watch?v=EK3tCffac5k", stored.OriginalPageUrl);
                Assert.Equal("youtube", stored.MediaProvider);
                Assert.Equal("EK3tCffac5k", stored.MediaId);
                Assert.Equal("1080p · MP4", stored.MediaQuality);
                Assert.Equal(expiry, stored.MediaExpiresAt);
                Assert.Equal("{\"Title\":\"Song\",\"Artist\":\"Band\",\"Album\":\"Record\"}", stored.MediaMetadataJson);
                Assert.Null(stored.UserAgent);
            }
        }
        finally
        {
            // SQLite may have created WAL and backup files; clean only our disposable folder.
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Ordinary_downloads_have_no_media_metadata()
    {
        var job = new DownloadJob { SourceUrl = "https://example.com/document.pdf" };
        Assert.Null(job.OriginalPageUrl);
        Assert.Null(job.MediaProvider);
        Assert.Null(job.MediaExpiresAt);
        Assert.Null(job.MediaMetadataJson);
    }

    [Theory]
    [InlineData("mp3")]
    [InlineData("flac")]
    [InlineData("ogg")]
    [InlineData("opus")]
    public void Recovery_manifest_keeps_valid_audio_tags_without_claiming_uncommitted_bytes(string extension)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vesper-audio-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string fileName = "song." + extension;
        string partialPath = Path.Combine(dir, fileName + ".part");
        byte[] partial = new byte[128];
        File.WriteAllBytes(partialPath, partial);
        const string metadataJson = "{\"Title\":\"Song\",\"Artist\":\"Band\",\"Album\":\"Record\"}";
        try
        {
            var job = new DownloadJob
            {
                Kind = JobKind.Http, SourceUrl = "https://cdn.example.com/" + fileName, FileName = fileName,
                DestinationFolder = dir, PartialPath = partialPath, TotalBytes = 512, MediaMetadataJson = metadataJson,
                MediaThumbnailUrl = "https://cdn.example.com/cover.png?signature=private"
            };
            job.Extents.Add(new ByteRange(0, partial.Length));
            RecoveryManifest.Write(job);

            Assert.True(RecoveryManifest.TryRecover(RecoveryManifest.PathFor(partialPath), out DownloadJob recovered, out string problem), problem);
            Assert.True(MediaMergePlan.TryParseMetadata(recovered.MediaMetadataJson, out MediaMergeMetadata? recoveredMetadata));
            Assert.Equal("Song", recoveredMetadata!.Title);
            Assert.Equal("Band", recoveredMetadata.Artist);
            Assert.Equal("Record", recoveredMetadata.Album);
            Assert.Equal("https://cdn.example.com/cover.png", recovered.MediaThumbnailUrl);
            string sidecar = File.ReadAllText(RecoveryManifest.PathFor(partialPath));
            Assert.DoesNotContain("signature=private", sidecar, StringComparison.Ordinal);
            if (OperatingSystem.IsWindows())
            {
                Assert.Contains("vesper-dpapi:1:", sidecar);
                Assert.DoesNotContain("Song", sidecar, StringComparison.Ordinal);
                Assert.DoesNotContain("Band", sidecar, StringComparison.Ordinal);
                Assert.DoesNotContain("Record", sidecar, StringComparison.Ordinal);
            }
            Assert.Equal(partial.Length, recovered.Extents.End);
            Assert.False(recovered.Extents.Covers(0, 512));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [WindowsFact]
    public void Recovery_metadata_accepts_legacy_plaintext_and_rejects_unreadable_protection_without_removing_bytes()
    {
        string dir = Directory.CreateTempSubdirectory("vesper-recovery-protected-").FullName;
        try
        {
            string partial = Path.Combine(dir, "audio.mp3.part");
            byte[] bytes = [1, 2, 3, 4];
            File.WriteAllBytes(partial, bytes);
            const string metadata = "{\"Title\":\"Sensitive title\",\"Artist\":\"Sensitive artist\"}";
            var job = new DownloadJob
            {
                SourceUrl = "https://example.test/audio.mp3?signature=secret",
                FileName = "audio.mp3", DestinationFolder = dir, PartialPath = partial,
                TotalBytes = 32, MediaMetadataJson = metadata
            };
            job.Extents.Add(new ByteRange(0, bytes.Length));
            RecoveryManifest.Write(job);
            string manifest = RecoveryManifest.PathFor(partial);
            var envelope = JsonNode.Parse(File.ReadAllText(manifest))!.AsObject();
            var body = JsonNode.Parse(envelope["Body"]!.GetValue<string>())!.AsObject();
            string protectedValue = body["MediaMetadataJson"]!.GetValue<string>();
            Assert.StartsWith("vesper-dpapi:1:", protectedValue);

            void Rewrite(string value)
            {
                body["MediaMetadataJson"] = value;
                string json = body.ToJsonString();
                envelope["Body"] = json;
                envelope["Check"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
                // Rewrite the same file, preserving its recorded file identity.
                File.WriteAllText(manifest, envelope.ToJsonString());
            }

            Rewrite(metadata);
            Assert.True(RecoveryManifest.TryRecover(manifest, out DownloadJob legacy, out string problem), problem);
            Assert.True(MediaMergePlan.TryParseMetadata(legacy.MediaMetadataJson, out var tags));
            Assert.Equal("Sensitive title", tags!.Title);

            Rewrite("vesper-dpapi:1:not valid base64!");
            Assert.False(RecoveryManifest.TryRecover(manifest, out _, out _));
            Assert.Equal(bytes, File.ReadAllBytes(partial));
            Assert.True(File.Exists(manifest));

            Rewrite(protectedValue);
            Assert.True(RecoveryManifest.TryRecover(manifest, out DownloadJob restored, out problem), problem);
            Assert.Equal(bytes.LongLength, restored.Extents.TotalBytes);
            Assert.True(MediaMergePlan.TryParseMetadata(restored.MediaMetadataJson, out tags));
            Assert.Equal("Sensitive title", tags!.Title);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("mp3")]
    [InlineData("flac")]
    [InlineData("ogg")]
    [InlineData("opus")]
    public void Discovered_audio_metadata_is_accepted_only_for_supported_output_extensions(string extension)
    {
        using var harness = new Harness();
        const string metadata = "{\"Title\":\"Song\",\"Artist\":\"Band\"}";
        AddResult result = harness.Engine.Add(new AddRequest("https://cdn.example.com/song." + extension,
            FileName: "song." + extension, StartNow: false, Kind: JobKind.Http, MediaProvider: "bandcamp",
            MediaMetadataJson: metadata));

        Assert.True(result.Ok, result.Message);
    }

    [Fact]
    public void Discovered_audio_metadata_rejects_unknown_extensions()
    {
        using var harness = new Harness();
        AddResult result = harness.Engine.Add(new AddRequest("https://cdn.example.com/song.vorbi",
            FileName: "song.vorbi", StartNow: false, Kind: JobKind.Http, MediaProvider: "bandcamp",
            MediaMetadataJson: "{\"Title\":\"Song\"}"));

        Assert.Equal(AddStatus.Invalid, result.Status);
    }

    [Fact]
    public void Version5DatabaseMigratesMp3MetadataWithoutLosingExistingJobs()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vesper-mp3-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "jobs.db");
        Guid id = Guid.NewGuid();
        try
        {
            using (var store = JobStore.Open(path))
            {
                store.Save(new DownloadJob
                {
                    Id = id, SourceUrl = "https://cdn.example.com/song.mp3", FileName = "song.mp3",
                    DestinationFolder = dir, PartialPath = Path.Combine(dir, "song.vpart"), MediaProvider = "bandcamp"
                });
            }
            using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                raw.Open();
                using var command = raw.CreateCommand();
                command.CommandText = """
                    DROP INDEX events_event_id;
                    DROP INDEX events_case_id;
                    DROP INDEX events_job_id;
                    ALTER TABLE events DROP COLUMN event_id;
                    ALTER TABLE events DROP COLUMN case_id;
                    ALTER TABLE events DROP COLUMN attempt_id;
                    ALTER TABLE events DROP COLUMN outcome_code;
                    ALTER TABLE events DROP COLUMN outcome_stage;
                    ALTER TABLE events DROP COLUMN outcome_type;
                    ALTER TABLE jobs DROP COLUMN delivery_elapsed_ms;
                    ALTER TABLE jobs DROP COLUMN published_file_identity;
                    ALTER TABLE jobs DROP COLUMN final_resource_identity;
                    ALTER TABLE jobs DROP COLUMN pending_conversion_identity;
                    ALTER TABLE jobs DROP COLUMN publication_copy_identity;
                    ALTER TABLE jobs DROP COLUMN partial_identity;
                    ALTER TABLE jobs DROP COLUMN published_sha256;
                    ALTER TABLE jobs DROP COLUMN media_metadata_json;
                    PRAGMA user_version = 5;
                    """;
                command.ExecuteNonQuery();
            }

            using var migrated = JobStore.Open(path);
            DownloadJob retained = Assert.Single(migrated.LoadAll());
            Assert.Equal(id, retained.Id);
            Assert.Equal("bandcamp", retained.MediaProvider);
            Assert.Null(retained.MediaMetadataJson);
            retained.MediaMetadataJson = "{\"Title\":\"Song\",\"Artist\":\"Band\",\"Album\":\"Record\"}";
            retained.PartialIdentity = "partial-id";
            retained.FinalResourceIdentity = "resource-id";
            retained.PublishedFileIdentity = "file-id";
            migrated.Save(retained);

            DownloadJob roundTrip = Assert.Single(migrated.LoadAll());
            Assert.Equal(retained.MediaMetadataJson, roundTrip.MediaMetadataJson);
            Assert.Equal(retained.PartialIdentity, roundTrip.PartialIdentity);
            Assert.Equal(retained.FinalResourceIdentity, roundTrip.FinalResourceIdentity);
            Assert.Equal(retained.PublishedFileIdentity, roundTrip.PublishedFileIdentity);
            Assert.Equal(14, JobStore.SchemaVersion);
            Assert.Null(roundTrip.DeliveryElapsedMilliseconds);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
