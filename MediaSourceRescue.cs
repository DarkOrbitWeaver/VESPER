using System.Security.Cryptography;
using System.Text;
using Vesper.Engine;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Formats;
using Vesper.MediaResolver.Models;

namespace VESPER;

/// <summary>
/// Gets a fresh set of links for a media download whose signed URLs expired, without losing the saved bytes.
/// Re-resolves the original page, rebuilds the plan for exactly the formats the job was started with, and
/// lets the engine decide whether the new plan continues the old data (same ids, sizes and identities).
/// Used by the Rescue window and automatically when a supported media link expires.
/// </summary>
internal static class MediaSourceRescue
{
    private sealed record AttemptWindow(DateTime StartedUtc, HashSet<string> Sources);
    private static readonly Dictionary<Guid, AttemptWindow> AutomaticAttempts = [];
    private const int MaxTrackedJobs = 1024;
    private const int MaxSourcesPerHour = 3;
    private static readonly SemaphoreSlim AutomaticSlots = new(3, 3);

    public static bool CanRefresh(JobSnapshot job) =>
        (job.Kind is JobKind.Http or JobKind.Merge or JobKind.Dash or JobKind.Hls)
        && !(job.Kind == JobKind.Hls && job.MediaFormatId?.StartsWith("subtitle:", StringComparison.Ordinal) == true)
        && job.OriginalPageUrl is not null && job.MediaId is not null && job.MediaFormatId is not null;

    /// <summary>At most three distinct failed delivery routes per hour; never loop on the same address.</summary>
    public static bool ShouldTryAutomatically(JobSnapshot job)
    {
        if (!CanRefresh(job)) return false;
        bool hasReliableIdentity = job.Identity >= IdentityLevel.LastModified || job.HasExpectedHash || job.HasPieceMap;
        bool genericProvider = job.MediaProvider is "generic" or "declarative-pack";
        if (!(job.State == JobState.NeedsLink && job.Reason is ("expired" or "forbidden")
            || job.Kind != JobKind.Merge && !job.IsLiveRecording && job.Output == MediaOutput.Original
                && DownloadEngine.IsRecoverableDeliveryFailure(job.State, job.Reason))
            || job.IsUnacceptedBrowserCapture || string.IsNullOrWhiteSpace(job.MediaProvider)
            || (genericProvider && !hasReliableIdentity)
            || string.IsNullOrWhiteSpace(job.MediaId)
            || string.IsNullOrWhiteSpace(job.MediaFormatId)) return false;
        lock (AutomaticAttempts)
        {
            DateTime now = DateTime.UtcNow;
            foreach (Guid stale in AutomaticAttempts
                .Where(pair => now - pair.Value.StartedUtc >= TimeSpan.FromHours(1))
                .Select(pair => pair.Key).ToArray())
                AutomaticAttempts.Remove(stale);
            if (!AutomaticAttempts.TryGetValue(job.Id, out AttemptWindow? window))
            {
                if (AutomaticAttempts.Count >= MaxTrackedJobs) return false;
                AutomaticAttempts[job.Id] = window = new AttemptWindow(now, new HashSet<string>(StringComparer.Ordinal));
            }
            if (window.Sources.Count >= MaxSourcesPerHour) return false;
            return window.Sources.Add(SourceKey(job.Kind, job.SourceUrl));
        }
    }

    internal static void ForgetAutomaticAttempt(Guid id)
    {
        lock (AutomaticAttempts) AutomaticAttempts.Remove(id);
    }

    private static string SourceKey(JobKind kind, string url) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}|{url}")));

    private static bool AlreadyFailed(Guid id, JobKind kind, string url)
    {
        lock (AutomaticAttempts)
            return AutomaticAttempts.TryGetValue(id, out AttemptWindow? window)
                && window.Sources.Contains(SourceKey(kind, url));
    }

    internal static async Task<RescueResult> RefreshAutomaticallyAsync(DownloadEngine engine, JobSnapshot job, ResolverOptions network,
        CancellationToken ct)
    {
        await AutomaticSlots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!StillAwaitingSource(engine, job))
                return new(false, RescueMode.None, "The download changed before automatic recovery started.", 0);
            return await RefreshAsync(engine, job, network, ct, automatic: true).ConfigureAwait(false);
        }
        finally { AutomaticSlots.Release(); }
    }

    public static async Task<RescueResult> RefreshAsync(DownloadEngine engine, JobSnapshot job, ResolverOptions network,
        CancellationToken ct, bool automatic = false)
    {
        if (!Uri.TryCreate(job.OriginalPageUrl, UriKind.Absolute, out Uri? page))
            return new RescueResult(false, RescueMode.None, "The original page address is missing. Saved data was kept.", 0);

        using var resolver = new DefaultMediaResolver(network);
        var discovery = await Task.Run(() => resolver.ResolveAsync(new MediaDiscoveryRequest
        { Url = page, Options = new DiscoveryOptions { CollectionIntent = CollectionIntent.ItemOnly } }, ct), ct);
        if (discovery.Item is not { } item)
            return new RescueResult(false, RescueMode.None,
                discovery.Error?.UserMessage ?? "The original page could not be resolved. Saved data was kept.", 0);
        if (item.MediaId is null)
            return new RescueResult(false, RescueMode.None, "The source does not expose a verifiable media identity. Saved data was kept.", 0);

        if (item.Provider != job.MediaProvider || item.MediaId != job.MediaId)
            return new RescueResult(false, RescueMode.None, "The refreshed media identity differs. Saved data was kept.", 0);
        if (job.Kind == JobKind.Merge) return await RefreshMergeAsync(engine, job, item, ct, automatic);
        return await RefreshSelectedAsync(engine, job, item, ct, automatic);
    }

    internal static async Task<RescueResult> RefreshSelectedAsync(DownloadEngine engine, JobSnapshot job, MediaItem item,
        CancellationToken ct, bool automatic)
    {
        StreamProtocol protocol = job.Kind switch
        {
            JobKind.Dash => StreamProtocol.Dash,
            JobKind.Hls => StreamProtocol.Hls,
            _ => StreamProtocol.Http
        };
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool deliveryFailed = DownloadEngine.IsRecoverableDeliveryFailure(job.State, job.Reason);
        var exact = item.Representations.Where(r => r.Id == job.MediaFormatId && (r.ExpiresAt is null || r.ExpiresAt > now))
            .GroupBy(r => (r.Protocol, r.Url.AbsoluteUri)).Select(group => group.First()).ToArray();
        RescueResult last = new(false, RescueMode.None, "The exact selected format is unavailable. Saved data was kept.", 0);
        // Try the original delivery first. Different URLs with the exact format ID are not
        // assumed equivalent: each goes through the engine's independent identity checks.
        foreach (MediaRepresentation format in exact.Where(r => r.Protocol == protocol && !deliveryFailed
            && (!automatic || job.Kind != JobKind.Http || r.Context.HasCredentials
                || !AlreadyFailed(job.Id, job.Kind, r.Url.AbsoluteUri))).Take(3))
        {
            ct.ThrowIfCancellationRequested();
            if (automatic && !StillAwaitingSource(engine, job)) return last;
            MediaItem narrowed = item with { Representations = [format] };
            last = job.Kind switch
            {
                JobKind.Http => await RefreshDirectAsync(engine, job, narrowed, ct, automatic ? job.SourceUrl : null),
                JobKind.Dash => await RefreshDashAsync(engine, job, narrowed, ct, automatic),
                _ => await RefreshLiveHlsAsync(engine, job, narrowed, ct, automatic ? job.SourceUrl : null)
            };
            if (last.Accepted) return last;
            if (automatic && !StillAwaitingSource(engine, job)) return last;
        }
        if (!(job.State == JobState.NeedsLink && job.Reason is ("expired" or "forbidden") || deliveryFailed)
            || job.Output != MediaOutput.Original || job.IsLiveRecording || !StillAwaitingSource(engine, job))
            return last;
        var preferred = engine.PreferredMediaDelivery(item.Provider, exact.Select(r => r.Protocol switch
        {
            StreamProtocol.Http => JobKind.Http, StreamProtocol.Hls => JobKind.Hls,
            StreamProtocol.Dash => JobKind.Dash, _ => JobKind.Merge
        }).Distinct().ToArray(), pageUrl: job.OriginalPageUrl);
        int probesRemaining = 3;
        foreach (MediaRepresentation format in exact.Where(r => !r.IsLive
            && (r.Protocol != protocol && r.Protocol is (StreamProtocol.Http or StreamProtocol.Dash or StreamProtocol.Hls)
                || r.Protocol == protocol && r.Url.AbsoluteUri != job.SourceUrl))
            .OrderByDescending(r => preferred == (r.Protocol switch
            {
                StreamProtocol.Http => JobKind.Http, StreamProtocol.Hls => JobKind.Hls,
                StreamProtocol.Dash => JobKind.Dash, _ => JobKind.Merge
            })))
        {
            ct.ThrowIfCancellationRequested();
            if (!StillAwaitingSource(engine, job)) return last;
            if (!TryRefreshCredentials(format, out var secrets, out _)) continue;
            var prefs = format.HasVideo ? FormatPreferences.BestQuality : FormatPreferences.AudioOnly with { AudioCodecs = [] };
            (MediaDownloadChoice? choice, _) = MediaTransferBridge.Prepare(item with { Representations = [format] }, prefs);
            if (choice is null || choice.Kind is not (JobKind.Http or JobKind.Dash or JobKind.Hls)
                || choice.Kind == job.Kind && choice.Url == job.SourceUrl
                || choice.Output != job.Output || choice.FormatId != job.MediaFormatId || choice.Quality != job.MediaQuality
                || choice.SubtitleTracks is { Count: > 0 } || choice.MediaMetadataJson is not null
                || automatic && AlreadyFailed(job.Id, choice.Kind, choice.Url)) continue;
            // HLS choices intentionally omit a filename extension until the engine parses the media playlist.
            // Preserve the existing container; the import independently checks the playlist's actual container.
            string fileName = choice.Kind == JobKind.Hls
                ? Path.ChangeExtension(choice.FileName, Path.GetExtension(job.FileName)) : choice.FileName;
            last = await engine.SwitchMediaAcquisitionAsync(job.Id,
                new MediaAcquisitionReplacement(new ResolvedMediaSource(item.Provider, item.MediaId!, format.Id,
                    choice.Url, choice.ExpiresAt, secrets, format.Context.HostCookies, format.Context.Origin), choice.Kind, fileName, choice.Quality!,
                    choice.MediaPlanJson, format.FileSizeIsEstimate ? null : format.FileSize, choice.Referer, choice.UserAgent),
                job.SourceUrl, ct).ConfigureAwait(false);
            if (last.Accepted || --probesRemaining == 0 || !StillAwaitingSource(engine, job)) return last;
        }
        return last;
    }

    private static bool StillAwaitingSource(DownloadEngine engine, JobSnapshot job) =>
        engine.Snapshot(job.Id) is { } current && current.State == job.State && current.Reason == job.Reason
        && current.SourceUrl == job.SourceUrl
        && (current.State == JobState.NeedsLink && current.Reason is ("expired" or "forbidden")
            || DownloadEngine.IsRecoverableDeliveryFailure(current.State, current.Reason));

    internal static async Task<RescueResult> RefreshDirectAsync(DownloadEngine engine, JobSnapshot job, MediaItem item, CancellationToken ct,
        string? expectedExpiredSource = null)
    {
        MediaRepresentation? format = item.Representations.FirstOrDefault(r => r.Id == job.MediaFormatId);
        if (format is null || format.Protocol != StreamProtocol.Http)
            return new RescueResult(false, RescueMode.None,
                "The exact format or its required request context is unavailable. Restart as a separate copy; saved data was kept.", 0);
        if (!TryRefreshCredentials(format, out IReadOnlyDictionary<string, string>? secrets, out string? error))
            return new RescueResult(false, RescueMode.None, error!, 0);
        return await engine.RefreshMediaSourceAsync(job.Id, new ResolvedMediaSource(item.Provider,
            item.MediaId!, format.Id, format.Url.AbsoluteUri, format.ExpiresAt, secrets,
            format.Context.HostCookies, format.Context.Origin), ct, expectedExpiredSource);
    }

    internal static async Task<RescueResult> RefreshLiveHlsAsync(DownloadEngine engine, JobSnapshot job, MediaItem item, CancellationToken ct,
        string? expectedExpiredSource = null)
    {
        MediaRepresentation? format = item.Representations.FirstOrDefault(r => r.Id == job.MediaFormatId);
        if (format is null || format.Protocol != StreamProtocol.Hls)
            return new RescueResult(false, RescueMode.None,
                "The exact HLS stream format or its required request context is unavailable. Saved data was kept.", 0);
        if (!TryRefreshCredentials(format, out IReadOnlyDictionary<string, string>? secrets, out string? error))
            return new RescueResult(false, RescueMode.None, error!, 0);
        return await engine.RefreshMediaSourceAsync(job.Id, new ResolvedMediaSource(item.Provider,
            item.MediaId!, format.Id, format.Url.AbsoluteUri, format.ExpiresAt, secrets,
            format.Context.HostCookies, format.Context.Origin), ct, expectedExpiredSource);
    }

    private static async Task<RescueResult> RefreshDashAsync(DownloadEngine engine, JobSnapshot job, MediaItem item,
        CancellationToken ct, bool automatic)
    {
        MediaRepresentation? format = item.Representations.FirstOrDefault(r => r.Id == job.MediaFormatId);
        if (format is null || format.Protocol != StreamProtocol.Dash || item.Provider != job.MediaProvider || item.MediaId != job.MediaId)
            return new RescueResult(false, RescueMode.None, "The exact DASH representation is unavailable. Saved data was kept.", 0);
        if (!TryRefreshCredentials(format, out IReadOnlyDictionary<string, string>? secrets, out string? error))
            return new RescueResult(false, RescueMode.None, error!, 0);
        var prefs = format.HasVideo ? FormatPreferences.BestQuality : FormatPreferences.AudioOnly with { AudioCodecs = [] };
        (MediaDownloadChoice? choice, string? planningError) = MediaTransferBridge.Prepare(item with { Representations = [format] }, prefs);
        if (choice is not { Kind: JobKind.Dash, MediaPlanJson: { } plan })
            return new RescueResult(false, RescueMode.None, planningError ?? "The refreshed DASH representation cannot be planned safely.", 0);
        return await engine.RefreshDashPlanAsync(job.Id, new ResolvedMediaSource(item.Provider, item.MediaId!,
            format.Id, choice.Url, choice.ExpiresAt, secrets, format.Context.HostCookies, format.Context.Origin),
            plan, ct, automatic ? job.SourceUrl : null).ConfigureAwait(false);
    }

    internal static bool TryRefreshCredentials(MediaRepresentation format, out IReadOnlyDictionary<string, string>? secrets, out string? error)
    {
        secrets = null;
        error = null;
        if (format.Context.SensitiveHeaders.Keys.Any(name => !name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)))
        {
            error = "The exact format or its required request context is unavailable. Restart as a separate copy; saved data was kept.";
            return false;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Preserve exact-path cookies separately. HeadersFor would flatten a
        // scoped Cookie into an origin-wide secret during refresh.
        foreach (KeyValuePair<string, string> header in format.Context.PrimaryCredentialsFor(format.Url) ?? new Dictionary<string, string>())
        {
            string? name = header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ? "Cookie"
                : header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ? "Authorization" : null;
            if (name is not null && !headers.TryAdd(name, header.Value))
            {
                error = "The exact format or its required request context is unavailable. Restart as a separate copy; saved data was kept.";
                return false;
            }
        }
        if (format.Context.HasCredentials && headers.Count == 0 && format.Context.HostCookies.Count == 0)
        {
            error = "The refreshed link requires credentials that are not authorized for that media host. Saved data was kept.";
            return false;
        }

        if (headers.Count > 0) secrets = headers;
        return true;
    }

    // A merge job's format id is "videoId+audioId" (or one id for audio only). Restrict the item to exactly
    // those formats and let the planner build the same plan again with fresh links.
    private static async Task<RescueResult> RefreshMergeAsync(DownloadEngine engine, JobSnapshot job, MediaItem item,
        CancellationToken ct, bool automatic)
    {
        if (item.Provider != job.MediaProvider || item.MediaId != job.MediaId)
            return new RescueResult(false, RescueMode.None, "The refreshed media identity differs. Saved data was kept.", 0);
        string[] ids = job.MediaFormatId!.Split('+', StringSplitOptions.RemoveEmptyEntries);
        MediaRepresentation[] same = item.Representations.Where(r => ids.Contains(r.Id)).ToArray();
        if (same.Length != ids.Length)
            return new RescueResult(false, RescueMode.None,
                "The source no longer offers the same formats. Saved data was kept; restart as a separate copy.", 0);

        MediaMergePlan? saved = engine.GetSavedMergePlan(job.Id);
        if (saved is null)
            return new RescueResult(false, RescueMode.None, "The saved media plan is unavailable. Saved data was kept.", 0);
        var subtitles = new List<SubtitleTrack>();
        foreach (MergeSubtitle selected in saved.Subtitles)
        {
            // The engine fingerprints subtitle URLs, including their query. Do not substitute a different track.
            var matches = item.Subtitles.Where(track =>
                track.Url.AbsoluteUri == selected.Url
                && track.Format.Equals(selected.Format, StringComparison.OrdinalIgnoreCase)
                && Vesper.MediaResolver.Utilities.TextUtil.NormalizeLang(track.Language) == selected.Language).ToArray();
            if (matches.Length != 1)
                return new RescueResult(false, RescueMode.None, "A selected subtitle is no longer available at its verified address. Saved data was kept.", 0);
            subtitles.Add(matches[0]);
        }
        bool audioOnly = same.All(r => !r.HasVideo);
        var prefs = (audioOnly ? FormatPreferences.AudioOnly with { AudioCodecs = [] } : FormatPreferences.BestQuality) with
        {
            Container = saved.OutputContainer, ContainerStrict = true,
            EmbedSubtitles = subtitles.Count > 0, IncludeAutoSubtitles = true,
            SubtitleLanguages = subtitles.Select(track => track.Language).ToArray()
        };
        (MediaDownloadChoice? choice, string? error) = MediaTransferBridge.Prepare(
            item with { Representations = same, Subtitles = subtitles }, prefs,
            clipStartSeconds: saved.ClipRange?.StartSeconds, clipEndSeconds: saved.ClipRange?.EndSeconds);
        if (choice is not { Kind: JobKind.Merge, MediaPlanJson: { } plan })
            return new RescueResult(false, RescueMode.None,
                error ?? "The refreshed source cannot be planned the same way. Saved data was kept.", 0);
        if (choice.Secrets is { Count: > 0 } || choice.HostCookies is { Count: > 0 } || !string.IsNullOrEmpty(choice.OriginHeader))
            return await engine.RefreshMergePlanWithCredentialsAsync(job.Id, plan, choice.ExpiresAt,
                choice.Secrets ?? new Dictionary<string, string>(), ct, automatic ? job.SourceUrl : null,
                choice.HostCookies, choice.OriginHeader)
                .ConfigureAwait(false);
        return await engine.RefreshMergePlanAsync(job.Id, plan, choice.ExpiresAt, ct, automatic ? job.SourceUrl : null).ConfigureAwait(false);
    }
}
