using Vesper.Engine;

namespace Vesper.Tests;

public sealed class MediaDeliveryHistoryTests
{
    private static readonly DateTime Now = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
    private static readonly JobKind[] Both = [JobKind.Http, JobKind.Hls];

    private static DownloadJob Job(string provider, JobKind kind, bool completed, DateTime? at = null) => new()
    {
        MediaProvider = provider, Kind = kind, State = completed ? JobState.Completed : JobState.NeedsAttention,
        CompletedUtc = completed ? at ?? Now : null, UpdatedUtc = at ?? Now,
        PublishedSha256 = completed ? new string('a', 64) : null, TotalBytes = 1000,
        Reason = completed ? "" : "invalid-container"
    };

    [Fact]
    public void LearnsOnlyFromStronglyDifferentNativeOutcomesAndPreservesLocalEvidence()
    {
        var history = new MediaDeliveryHistory();
        for (int i = 0; i < 6; i++)
        {
            history.Observe(Job("adapter-a", JobKind.Http, true));
            history.Observe(Job("adapter-a", JobKind.Hls, false));
        }
        Assert.Equal(JobKind.Http, history.Preferred("adapter-a", Both, Now));
        Assert.Null(history.Preferred("unseen", Both, Now)); // one site family cannot generalize
        for (int i = 0; i < 6; i++)
        {
            history.Observe(Job("adapter-b", JobKind.Http, true));
            history.Observe(Job("adapter-b", JobKind.Hls, false));
        }
        Assert.Equal(JobKind.Http, history.Preferred("unseen", Both, Now));
        Assert.Null(history.Preferred("unseen", [JobKind.Http, JobKind.Hls, JobKind.Dash], Now));
        for (int i = 0; i < 6; i++)
        {
            history.Observe(Job("adapter-c", JobKind.Http, false));
            history.Observe(Job("adapter-c", JobKind.Hls, true));
        }
        Assert.Equal(JobKind.Hls, history.Preferred("adapter-c", Both, Now));
    }

    [Fact]
    public void GenericOriginsLearnIndependentlyWithoutBorrowingAnotherOriginOutcome()
    {
        var history = new MediaDeliveryHistory();
        for (int i = 0; i < 6; i++)
        {
            foreach (var (page, kind, success) in new[]
            {
                ("https://a.example/watch", JobKind.Http, true),
                ("https://a.example/watch", JobKind.Hls, false),
                ("https://b.example/watch", JobKind.Http, false),
                ("https://b.example/watch", JobKind.Hls, true)
            })
            {
                var job = Job("generic", kind, success);
                job.OriginalPageUrl = page + "?item=" + i;
                history.Observe(job);
            }
        }
        Assert.Equal(JobKind.Http, history.Preferred("generic", Both, Now, pageUrl: "https://a.example/other"));
        Assert.Equal(JobKind.Hls, history.Preferred("generic", Both, Now, pageUrl: "https://b.example/other"));
        Assert.Null(history.Preferred("generic", Both, Now, pageUrl: "https://c.example/watch"));
        Assert.Null(history.Preferred("generic", Both, Now, pageUrl: "https://a.example:8443/watch"));
    }

    [Fact]
    public void NoEvidenceFromQueueAcceptanceChromeUserCancellationOrMissingPublication()
    {
        var history = new MediaDeliveryHistory();
        var queued = Job("adapter", JobKind.Http, true);
        queued.State = JobState.Queued;
        var cancelled = Job("adapter", JobKind.Http, false);
        cancelled.State = JobState.Cancelled;
        var chrome = Job("adapter", JobKind.BrowserFile, true);
        var noDigest = Job("adapter", JobKind.Http, true);
        noDigest.PublishedSha256 = null;
        var local = Job("adapter", JobKind.Http, false);
        local.Reason = "destination";
        foreach (var row in new[] { queued, cancelled, chrome, noDigest, local }) history.Observe(row);
        Assert.Equal(0, history.Count);
        var success = Job("adapter", JobKind.Http, true);
        history.Observe(success);
        history.Observe(success);
        Assert.Equal(1, history.Count);
        success.State = JobState.Queued;
        history.Observe(success);
        Assert.Equal(0, history.Count);
    }

    [Fact]
    public void SpeedPreferenceRequiresComparableIndependentSuccessfulRuns()
    {
        var history = new MediaDeliveryHistory();
        const long size = 4 * 1024 * 1024;
        for (int i = 0; i < 6; i++)
        {
            var fast = Job("adapter", JobKind.Http, true);
            var slow = Job("adapter", JobKind.Hls, true);
            fast.TotalBytes = slow.TotalBytes = size;
            fast.DeliveryElapsedMilliseconds = MediaDeliveryHistory.EligibleElapsed(fast, TimeSpan.FromSeconds(2));
            slow.DeliveryElapsedMilliseconds = MediaDeliveryHistory.EligibleElapsed(slow, TimeSpan.FromSeconds(5));
            history.Observe(fast);
            history.Observe(slow);
            Assert.Equal(i == 5 ? JobKind.Http : (JobKind?)null,
                history.Preferred("adapter", Both, Now, size));
        }
        Assert.Null(history.Preferred("adapter", Both, Now));
        Assert.Null(history.Preferred("adapter", Both, Now, size * 8));
        Assert.Null(history.Preferred("unseen", Both, Now, size));
        history.Observe(Job("adapter", JobKind.Http, false));
        Assert.Null(history.Preferred("adapter", Both, Now, size));
    }

    [Fact]
    public void VerifiedTimingSurvivesDatabaseReopenAndCannotTeachUnverifiedDelivery()
    {
        string root = Path.Combine(Path.GetTempPath(), "vesper-delivery-timing-" + Guid.NewGuid().ToString("N"));
        try
        {
            string path = Path.Combine(root, "jobs.db");
            const long size = 4 * 1024 * 1024;
            using (var store = JobStore.Open(path))
            {
                for (int i = 0; i < 6; i++)
                {
                    foreach (var (kind, duration) in new[] { (JobKind.Http, 2), (JobKind.Hls, 5) })
                    {
                        var job = Job("generic", kind, true);
                        job.OriginalPageUrl = "https://media.example/watch";
                        job.MediaId = "asset-" + i;
                        job.TotalBytes = size;
                        job.DeliveryElapsedMilliseconds = MediaDeliveryHistory.EligibleElapsed(job, TimeSpan.FromSeconds(duration));
                        Assert.Equal(duration * 1000L, job.DeliveryElapsedMilliseconds);
                        store.Save(job);
                    }
                }
            }
            var history = new MediaDeliveryHistory();
            using (var reopened = JobStore.Open(path))
                foreach (var job in reopened.LoadAll()) history.Observe(job);
            Assert.Equal(JobKind.Http, history.Preferred("generic", Both, Now, size, "https://media.example/watch"));
            var invalid = Job("generic", JobKind.Http, true);
            invalid.TotalBytes = size;
            Assert.Null(MediaDeliveryHistory.EligibleElapsed(invalid, null));
            Assert.Null(MediaDeliveryHistory.EligibleElapsed(invalid, TimeSpan.FromMilliseconds(10)));
            invalid.Reason = "unverified-length";
            Assert.Null(MediaDeliveryHistory.EligibleElapsed(invalid, TimeSpan.FromSeconds(2)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void RepeatedUnknownProgramCopiesDoNotManufactureIndependentRouteEvidence()
    {
        var history = new MediaDeliveryHistory();
        for (int i = 0; i < 20; i++)
            foreach (var (kind, success) in new[] { (JobKind.Http, true), (JobKind.Hls, false) })
            {
                var job = Job("generic", kind, success);
                job.OriginalPageUrl = "https://media.example/watch?program=same";
                history.Observe(job);
            }
        Assert.Null(history.Preferred("generic", Both, Now, pageUrl: "https://media.example/watch"));
    }

    [Fact]
    public void RepeatedProgramCopiesDoNotManufactureIndependentRouteEvidence()
    {
        var history = new MediaDeliveryHistory();
        for (int i = 0; i < 12; i++)
        {
            var good = Job("generic", JobKind.Http, true);
            good.OriginalPageUrl = "https://media.example/watch";
            good.MediaId = "same-program";
            history.Observe(good);
            var bad = Job("generic", JobKind.Hls, false);
            bad.OriginalPageUrl = good.OriginalPageUrl;
            bad.MediaId = good.MediaId;
            history.Observe(bad);
        }
        Assert.Null(history.Preferred("generic", Both, Now, pageUrl: "https://media.example/watch"));
        for (int i = 0; i < 5; i++)
        {
            foreach (var (kind, success) in new[] { (JobKind.Http, true), (JobKind.Hls, false) })
            {
                var row = Job("generic", kind, success);
                row.OriginalPageUrl = "https://media.example/watch";
                row.MediaId = "independent-" + i;
                history.Observe(row);
            }
        }
        Assert.Equal(JobKind.Http, history.Preferred("generic", Both, Now, pageUrl: "https://media.example/watch"));
    }

    [Fact]
    public void UnverifiedLengthOrInvalidDigestCannotTeachSuccessfulDelivery()
    {
        var history = new MediaDeliveryHistory();
        var uncertain = Job("adapter", JobKind.Http, true);
        uncertain.Reason = "unverified-length";
        var invalid = Job("adapter", JobKind.Http, true);
        invalid.PublishedSha256 = new string('z', 64);
        history.Observe(uncertain);
        history.Observe(invalid);
        Assert.Equal(0, history.Count);
    }

    [Fact]
    public void BoundedHistoryForgetsRemovedRecordsAndIgnoresOldObservations()
    {
        var history = new MediaDeliveryHistory();
        for (int i = 0; i < 300; i++) history.Observe(Job("adapter", JobKind.Http, true, Now.AddDays(-60).AddSeconds(i)));
        Assert.Equal(256, history.Count);
        var records = Enumerable.Range(0, 6).Select(_ => Job("adapter", JobKind.Http, true)).ToArray();
        foreach (var record in records) history.Observe(record);
        for (int i = 0; i < 6; i++) history.Observe(Job("adapter", JobKind.Hls, false));
        Assert.Equal(JobKind.Http, history.Preferred("adapter", Both, Now));
        history.Forget(records[0].Id);
        Assert.Null(history.Preferred("adapter", Both, Now));
        Assert.Equal(255, history.Count);
        Assert.Null(history.Preferred("adapter", Both, Now.AddDays(31)));
    }
}
