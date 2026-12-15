using Vesper.MediaResolver.Core;
using Vesper.Engine;
using Vesper.MediaResolver.Models;

namespace VESPER;

/// <summary>
/// Turns validated browser requests into engine calls. VESPER chooses new download destinations.
/// "Success" is reported only after the engine has actually accepted the job.
/// </summary>
internal sealed partial class BrowserBridgeHandler(Form1 owner, DownloadEngine engine, Func<VesperPreferences> preferences)
{
    // Network settings are fixed for the engine lifetime. Share the resolver's
    // bounded HTTP pool and metadata cache across concurrent picker requests.
    private readonly object _resolverGate = new();
    private readonly AsyncLocal<BridgeRequest?>? _developmentRequest = engine?.Options.EnableDevelopmentTrace == true ? new() : null;
    private void RecordResolverDecision(DiscoveryDecision decision)
    {
        BridgeRequest? request = _developmentRequest?.Value;
        engine.RecordDevelopmentStep("resolver", decision.Phase, "observation",
            new ResolverDecisionTrace(decision, Guid.TryParse(request?.Id, out var id) ? id : (Guid?)null), ResolverDiagnosticJson.Default.ResolverDecisionTrace,
            request?.CaseId, request?.AttemptId);
    }
    private readonly MediaReviewReceipts _mediaReviews = new();
    internal Func<Uri, BrowserDiscoveryMessage, bool, MediaDiscoveryForm>? ReviewFactory { get; set; }
    private DefaultMediaResolver? _sharedResolver;
    private bool _resolverClosed;
    private DefaultMediaResolver SharedResolver
    {
        get
        {
            lock (_resolverGate)
            {
                ObjectDisposedException.ThrowIf(_resolverClosed, this);
                return _sharedResolver ??= new DefaultMediaResolver(EngineHost.MediaNetwork(options: engine.Options, persistRouteHistory: true,
                    developmentDecision: _developmentRequest is null ? null : RecordResolverDecision));
            }
        }
    }
    internal void CloseResolver()
    {
        lock (_resolverGate)
        {
            _resolverClosed = true;
            _sharedResolver?.Dispose();
            _sharedResolver = null;
        }
        DisposeMediaSessions();
    }

    public async Task<BridgeResponse> HandleAsync(BridgeRequest request, CancellationToken ct)
    {
        if (_developmentRequest is null) return await HandleRecordedAsync(request, ct);
        BridgeRequest? previous = _developmentRequest.Value;
        _developmentRequest.Value = request;
        try { return await HandleRecordedAsync(request, ct); }
        finally { _developmentRequest.Value = previous; }
    }

    private async Task<BridgeResponse> HandleRecordedAsync(BridgeRequest request, CancellationToken ct)
    {
        if (request.CaseId is null || request.AttemptId is null) return await HandleCoreAsync(request, ct);
        engine.RecordBridgeAcquisition(request);
        try
        {
            BridgeResponse reply = await HandleCoreAsync(request, ct);
            engine.RecordBridgeAcquisition(request, reply);
            return reply;
        }
        catch (OperationCanceledException)
        {
            // Cancellation of the connection is not proof that the job was cancelled.
            engine.RecordBridgeAcquisition(request, BridgeResponse.Fail(request.Id, "request-interrupted", ""));
            throw;
        }
        catch
        {
            engine.RecordBridgeAcquisition(request, BridgeResponse.Fail(request.Id, "request-error", ""));
            throw;
        }
    }

    private async Task<BridgeResponse> HandleCoreAsync(BridgeRequest request, CancellationToken ct)
    {
        switch (request.Type)
        {
            case "hello":
            {
                VesperPreferences current = preferences();
                return BridgeResponse.Success(request.Id, "VESPER is running.",
                    data: BrowserReplyJson.Element(new BrowserHello("VESPER", current.BrowserAction.ToString().ToLowerInvariant(),
                        CurrentBrowserSiteRules(), BrowserTransferProof.AcceptedBases, true,
                        Vesper.Shared.BuildInfo.Version(typeof(BrowserBridgeHandler).Assembly), current.BrowserDeveloperDiagnostics), BrowserReplyJson.Default.BrowserHello),
                    version: Vesper.Shared.BuildInfo.Number(typeof(BrowserBridgeHandler).Assembly));
            }

            case "browser-refresh":
            {
                if (request.RefreshSession is not Guid refresh)
                    return BridgeResponse.Fail(request.Id, "invalid", "Invalid refresh session.");
                if (request.Operation == "cancel") engine.CancelBrowserRefresh(refresh);
                var state = engine.BrowserRefreshState(refresh, request.Operation == "claim");
                return BridgeResponse.Success(request.Id, data: BrowserReplyJson.Element(state, BrowserReplyJson.Default.BrowserRefreshStatus));
            }

            case "capture-preflight":
                return BridgeResponse.Success(request.Id, "VESPER is ready for a browser download.",
                    data: BrowserReplyJson.Element(new BrowserPreflight(true, CurrentBrowserSiteRules(), BrowserTransferProof.AcceptedBases), BrowserReplyJson.Default.BrowserPreflight));

            case "probe":
                return BridgeResponse.Success(request.Id, data: BrowserReplyJson.Element(await engine.ProbeMediaAsync(request.Url!, ct), BrowserReplyJson.Default.MediaProbeResult));

            case "media-picker":
                return await NativeMediaPickerAsync(request, ct);

            case "media-review-open":
                return await OpenMediaReviewAsync(request, ct);

            case "media-review-status":
                return _mediaReviews.Status(request.Id);

            case "media-options":
            case "media-source-options":
            case "media-range-options":
            case "media-group-options":
                return await MediaOptionsAsync(request, ct);

            case "media-session-promote":
                return PromoteMediaSession(request);

            case "media-select":
                return SelectBrowserMedia(request);

            case "torrent-add":
                return owner.RequestTorrentFromBrowser(request.Url!, request.Items[0].Referer)
                    ? BridgeResponse.Success(request.Id)
                    : BridgeResponse.Fail(request.Id, "torrent-unavailable", "VESPER could not open this torrent.");

            case "media-selection-status":
                return AcceptedMediaSelection(request.Id);

            case "batch-review":
            case "submit":
            case "browser-submit":
            case "browser-capture":
                return await SubmitAsync(request, ct);

            case "browser-body":
                if (request.BrowserBody is { Operation: "begin", Automatic: true, Origin: { } origin }
                    && SiteRule.ForPage(SiteRule.Normalize(preferences().SiteRules), origin) is { NeverCapture: true })
                    return BridgeResponse.Fail(request.Id, "site-capture-disabled", "");
                return await engine.ReceiveBrowserBodyAsync(request.Id, request.BrowserBody!, ct, request.CaseId, request.AttemptId);

            case "browser-transfer":
                return await BrowserTransferAsync(request, ct);

            case "browser-diagnostics":
                return engine.RecordBrowserDiagnostics(request.Diagnostics!)
                    ? BridgeResponse.Success(request.Id)
                    : BridgeResponse.Fail(request.Id, "diagnostic-storage", "Could not save the browser diagnostics.");

            case "browser-managed":
                return await ManageChromeDownloadAsync(request, ct);

            case "browser-activity":
                // Chrome-owned downloads must never appear as VESPER jobs, even from older extensions.
                return BridgeResponse.Fail(request.Id, "chrome-owned", "Chrome downloads stay in Chrome.");

            default:
                return BridgeResponse.Fail(request.Id, "invalid", "Unknown request.");
        }
    }

    private async Task<BridgeResponse> ManageChromeDownloadAsync(BridgeRequest request, CancellationToken ct)
    {
        if (request.Operation == "complete")
            return BridgeResponse.Fail(request.Id, "chrome-owned", "Chrome-owned downloads stay in Chrome history.");

        BrowserActivity activity = request.Activity!;
        // Older extensions enrolled missed downloads automatically. Never show
        // those rows; following a Chrome transfer is an explicit user action.
        if (!activity.Explicit)
            return BridgeResponse.Fail(request.Id, "chrome-owned", "Chrome downloads stay in Chrome.");
        BrowserActivity allowed = FilterManagedActivity(activity, preferences().SiteRules, out string[] blocked);
        if (request.Operation == "connect")
        {
            if (blocked.Length > 0)
                return BridgeResponse.Fail(request.Id, "site-capture-disabled", "This site is set to keep downloads in Chrome.");
            owner.RequestShow();
            await owner.ApplyBrowserActivityAsync(allowed, ct, reconcile: false);
            IReadOnlyList<string> neverCaptureHosts = SiteRule.Normalize(preferences().SiteRules)
                .Where(rule => rule.NeverCapture).Select(rule => rule.Host).ToArray();
            return BridgeResponse.Success(request.Id, data: BrowserReplyJson.Element(new BrowserManagedConnect(true, new BrowserSiteRules(neverCaptureHosts), blocked), BrowserReplyJson.Default.BrowserManagedConnect));
        }

        return await WatchManagedBrowserActivityAsync(request.Id, allowed, blocked, ct);
    }

    private static BrowserActivity FilterManagedActivity(BrowserActivity activity, IEnumerable<SiteRule>? rules,
        out string[] blocked)
    {
        var allowedFiles = new List<BrowserActiveFile>();
        var blockedFiles = new List<string>();
        foreach (BrowserActiveFile file in activity.Files)
        {
            if (BlockedHost(file.Hosts!, rules) is not null) blockedFiles.Add(file.Id);
            else allowedFiles.Add(file);
        }
        blocked = [.. blockedFiles];
        return new BrowserActivity(activity.Profile, allowedFiles, activity.Explicit);
    }

    private static string? BlockedHost(IReadOnlyList<string> hosts, IEnumerable<SiteRule>? rules)
    {
        IReadOnlyList<SiteRule> siteRules = SiteRule.Normalize(rules);
        foreach (string host in hosts)
        {
            string address = host.Contains(':') ? "https://[" + host + "]/" : "https://" + host + "/";
            if (SiteRule.ForPage(siteRules, address) is { NeverCapture: true }) return host;
        }
        return null;
    }

    /// <summary>
    /// Browser and native Add Download share the same quality picker, resolver, format rules
    /// and engine. The browser may supply only validated media hints, never filenames or paths.
    /// </summary>
    // The request owns only opening the review. After Shown the desktop owns
    // consent, cancellation and submission; a disconnected browser cannot
    // close the dialog or authorize a second submission.
    private async Task<BridgeResponse> OpenMediaReviewAsync(BridgeRequest request, CancellationToken ct)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out Uri? page))
            return BridgeResponse.Fail(request.Id, "invalid", "The media page address is invalid.");
        var hints = MediaHints(request, page);
        if (!_mediaReviews.TryBegin(request.Id, out var opened))
            return opened;
        try
        {
            owner.BeginInvoke(async () =>
            {
                BridgeResponse result = BridgeResponse.Fail(request.Id, "cancelled", "No media was added.");
                try
                {
                    if (ct.IsCancellationRequested || !owner.CanRunStartupMaintenance)
                    {
                        result = BridgeResponse.Fail(request.Id, "review-unavailable", "Close the current desktop dialog and try again.");
                        return;
                    }
                    owner.ShowFromTray();
                    using var picker = ReviewFactory?.Invoke(page, hints, request.ReviewCollection)
                        ?? new MediaDiscoveryForm(preferences(), page, hints, request.ReviewCollection);
                    picker.Shown += (_, _) =>
                    {
                        _mediaReviews.Opened(request.Id);
                        picker.Activate();
                    };
                    if (picker.ShowDialog(owner) != DialogResult.OK || !owner.CanRunStartupMaintenance) return;
                    var jobs = picker.Selections.ToArray();
                    bool queue = picker.QueueOnly;
                    _mediaReviews.Preparing(request.Id);
                    result = await Task.Run(() => SubmitReviewedMedia(request, jobs, queue));
                    if (!owner.IsDisposed && !owner.Disposing)
                    {
                        int accepted = result.Results?.Count(x => x.Subtitle is not true && x.JobId is not null) ?? 0;
                        int rejected = result.Results?.Count(x => x.JobId is null) ?? 0;
                        if (!result.Ok || rejected > 0)
                            VesperMessageBox.Show(owner, accepted > 0 ? $"{accepted} media item(s) added; {rejected} selection(s) could not be added."
                                : result.Message, "Media review", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine(ex.GetType().Name, "VESPER media review");
                    result = BridgeResponse.Fail(request.Id, "review-failed", "The media review could not finish. Check VESPER before retrying.");
                }
                finally
                {
                    engine.RecordBridgeAcquisition(request, result);
                    _mediaReviews.Finish(request.Id, result);
                }
            });
            return await _mediaReviews.WaitForOpeningAsync(request.Id, ct);
        }
        catch (OperationCanceledException)
        {
            // The caller can reconcile the same request ID. Never close an
            // already-open review or replay an uncertain submission.
            return BridgeResponse.Fail(request.Id, "review-uncertain", "Check the desktop media review before retrying.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            var failure = BridgeResponse.Fail(request.Id, "app-unavailable", "VESPER couldn't open its media chooser.");
            _mediaReviews.Finish(request.Id, failure);
            return failure;
        }
    }

    private BridgeResponse SubmitReviewedMedia(BridgeRequest request, IReadOnlyList<MediaDownloadChoice> jobs, bool queue)
    {
        if (jobs.Count == 0) return BridgeResponse.Fail(request.Id, "cancelled", "No media was added.");
        var results = new List<BridgeResult>();
        bool primaryAccepted = false;
        for (int index = 0; index < jobs.Count; index++)
        {
            var job = jobs[index];
            if (job.IsSubtitle && !primaryAccepted)
            {
                results.Add(new BridgeResult(UrlPolicy.Redact(job.Url), "rejected", null, "The parent media was not accepted.", Subtitle: true));
                continue;
            }
            BridgeResult result;
            try { result = QueueMedia(job, queue, $"{request.Id}:{index}", request.CaseId, request.AttemptId); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                result = new BridgeResult(UrlPolicy.Redact(job.Url), "rejected", null,
                    "VESPER could not submit this selection. Check existing downloads.", Subtitle: job.IsSubtitle ? true : null);
            }
            results.Add(result);
            if (!job.IsSubtitle) primaryAccepted = result.JobId is not null;
        }
        return results.Any(x => x.Subtitle is not true && x.JobId is not null)
            ? BridgeResponse.Success(request.Id, results: results)
            : BridgeResponse.Fail(request.Id, "rejected", "No compatible media was accepted.") with { Results = results };
    }

    private async Task<BridgeResponse> NativeMediaPickerAsync(BridgeRequest request, CancellationToken ct)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out Uri? page))
            return BridgeResponse.Fail(request.Id, "invalid", "The media page address is invalid.");

        var hints = MediaHints(request, page);
        var finished = new TaskCompletionSource<(IReadOnlyList<MediaDownloadChoice> Jobs, bool Queue)>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            owner.BeginInvoke(() =>
            {
                if (ct.IsCancellationRequested) { finished.TrySetCanceled(ct); return; }
                try
                {
                    owner.ShowFromTray();
                    using var picker = new MediaDiscoveryForm(preferences(), page, hints, request.ReviewCollection);
                    using var registration = ActivateReview(picker, ct);
                    DialogResult outcome = picker.ShowDialog(owner);
                    finished.TrySetResult(outcome == DialogResult.OK
                        ? (picker.Selections, picker.QueueOnly)
                        : (Array.Empty<MediaDownloadChoice>(), false));
                }
                catch (Exception ex)
                {
                    finished.TrySetException(ex);
                }
            });
            (IReadOnlyList<MediaDownloadChoice> jobs, bool queue) = await finished.Task.WaitAsync(ct);
            return SubmitReviewedMedia(request, jobs, queue);
        }
        catch (OperationCanceledException)
        {
            return BridgeResponse.Fail(request.Id, "cancelled", "The media chooser was cancelled.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return BridgeResponse.Fail(request.Id, "app-unavailable", "VESPER couldn't open its media chooser.");
        }
    }

    private async Task<BridgeResponse> SubmitAsync(BridgeRequest request, CancellationToken ct)
    {
        bool browserCapture = request.Type is "browser-submit" or "browser-capture";
        if (browserCapture)
        {
            IReadOnlyList<SiteRule> siteRules = SiteRule.Normalize(preferences().SiteRules);
            if (request.Items.Any(item => IsNeverCaptureRule(item, siteRules)))
                return BridgeResponse.Fail(request.Id, "site-capture-disabled", "This site is set to keep automatic downloads in Chrome.");
        }

        // "ask" from the browser means "apply VESPER's own handoff setting"; download/queue are explicit overrides.
        string mode = request.Mode == "ask" ? preferences().BrowserAction.ToString().ToLowerInvariant() : request.Mode;
        if (browserCapture && mode == "ask") mode = "download";

        IReadOnlySet<int>? selected = null;
        IReadOnlySet<int> trustedChecksums = new HashSet<int>();
        bool startNow = mode == "download";
        string? folder = SiteFolderFor(request.Items);
        bool requiresReview = RequiresNativeReview(request);
        if (requiresReview) mode = "ask";
        if (requiresReview)
        {
            var reviewed = await ReviewBatchAsync(request, folder, ct);
            if (reviewed.Outcome == QuickDownloadForm.Outcome.Cancel || reviewed.Selected.Count == 0)
                return BridgeResponse.Fail(request.Id, "cancelled", "No files were selected in VESPER.");
            startNow = reviewed.Outcome == QuickDownloadForm.Outcome.Download;
            folder = reviewed.Folder;
            selected = reviewed.Selected;
            trustedChecksums = reviewed.TrustedChecksums;
        }
        else if (mode == "ask")
        {
            (QuickDownloadForm.Outcome outcome, string chosen) = await AskUserAsync(request, folder, ct);
            if (outcome == QuickDownloadForm.Outcome.Cancel)
                return BridgeResponse.Fail(request.Id, "cancelled", "Cancelled in VESPER.");
            startNow = outcome == QuickDownloadForm.Outcome.Download;
            folder = chosen;
        }

        var results = new List<BridgeResult>();
        for (int i = 0; i < request.Items.Count; i++)
        {
            if (selected is not null && !selected.Contains(i)) continue;
            BridgeItem item = request.Items[i];
            Dictionary<string, string>? secrets = null;
            if (item.Cookie is not null || item.Authorization is not null)
            {
                secrets = [];
                if (item.Cookie is not null) secrets["Cookie"] = item.Cookie;
                if (item.Authorization is not null) secrets["Authorization"] = item.Authorization;
            }

            var addRequest = new AddRequest(item.Url, folder, item.FileName, startNow, item.Referer, item.UserAgent,
                RequestId: $"{request.Id}:{i}", ExpectedSha256: ConfirmedChecksum(item, i, trustedChecksums),
                Kind: item.Kind == "hls" ? JobKind.Hls : JobKind.Http, Secrets: secrets, BrowserProof: request.BrowserProof,
                OriginalPageUrl: item.OriginalPageUrl, CaseId: request.CaseId, AttemptId: request.AttemptId);

            // A download waiting for a new link continues from this one instead of a second copy being started.
            if (request.ConfirmTransfer && request.RefreshSession is Guid refresh
                && await engine.OfferFreshLinkAsync(addRequest, ct, refresh) is { } waiting)
            {
                results.Add(new BridgeResult(UrlPolicy.Redact(item.Url), "started", waiting.ToString("D"),
                    "VESPER will continue its saved download from this link.", true, null));
                continue;
            }

            AddResult added = engine.Add(addRequest);

            string status = added.Status switch
            {
                AddStatus.Added => startNow && !added.StartDeferred ? "started" : "queued",
                AddStatus.AlreadySubmitted => "already-submitted",
                AddStatus.Duplicate => "duplicate",
                AddStatus.DestinationUnavailable => "destination",
                _ => "invalid"
            };
            bool? transferReady = null;
            string? transferReason = null;
            if (request.ConfirmTransfer && added.Ok)
                (transferReady, transferReason) = await ConfirmTransferAsync(added.JobId, startNow, request.BrowserProof is not null, ct);
            results.Add(new BridgeResult(UrlPolicy.Redact(item.Url), status,
                added.Ok || added.Status == AddStatus.Duplicate ? added.JobId.ToString("D") : null, added.Message,
                transferReady, transferReason));
        }

        bool anyAccepted = results.Any(r => r.Status is "started" or "queued" or "already-submitted");
        if (anyAccepted)
            return BridgeResponse.Success(request.Id, results: results);
        bool allDuplicate = results.All(r => r.Status == "duplicate");
        return new BridgeResponse(BridgeProtocol.Version, request.Id, false, allDuplicate ? "duplicate" : "rejected", results[0].Message, results);
    }

    internal static string? ConfirmedChecksum(BridgeItem item, int index, IReadOnlySet<int> confirmed) =>
        confirmed.Contains(index) ? item.Sha256 : null;

    internal static bool RequiresNativeReview(BridgeRequest request) => request.Type == "batch-review"
        || request.Items.Count > 1 || request.Items.Any(item => item.Sha256 is not null);

    private static bool IsNeverCaptureRule(BridgeItem item, IReadOnlyList<SiteRule> siteRules) =>
        SiteRule.ForPage(siteRules, item.Referer)?.NeverCapture == true
        || SiteRule.ForPage(siteRules, item.OriginalUrl)?.NeverCapture == true
        || SiteRule.ForPage(siteRules, item.Url)?.NeverCapture == true;

    private BrowserSiteRules CurrentBrowserSiteRules() => new(SiteRule.Normalize(preferences().SiteRules)
        .Where(rule => rule.NeverCapture).Select(rule => rule.Host).ToArray());

    internal string? SiteFolderFor(IReadOnlyList<BridgeItem> items)
    {
        if (items.Count == 0) return null;
        VesperPreferences current = preferences();
        SiteRule? first = SiteRule.ForPage(current.SiteRules, items[0].Referer ?? items[0].Url);
        if (first?.Folder is not { Length: > 0 } folder) return null;
        foreach (BridgeItem item in items)
        {
            SiteRule? rule = SiteRule.ForPage(current.SiteRules, item.Referer ?? item.Url);
            if (!string.Equals(rule?.Host, first.Host, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return folder;
    }

    /// <summary>
    /// Waits until VESPER has really received the file's first response. When it has not, the second value says why
    /// (the job's own reason, or "queued", "busy", "slow"), so Chrome can tell the user why it kept the download.
    /// </summary>
    private async Task<(bool Ready, string? Reason)> ConfirmTransferAsync(Guid id, bool startNow, bool staged, CancellationToken ct)
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? reason = null;
        void Inspect(JobSnapshot snapshot)
        {
            if (snapshot.Id != id) return;
            bool transferReady = staged
                ? snapshot.State == JobState.Downloading && snapshot.Reason == "browser-ready"
                    || snapshot.State == JobState.Queued && snapshot.Reason == "browser-queued"
                : snapshot.State == JobState.Completed && !snapshot.FileMissing
                    || snapshot.ProgressBytes > 0 && snapshot.State is (JobState.Downloading or JobState.Verifying or JobState.Finalizing or JobState.Converting);
            if (transferReady) ready.TrySetResult(true);
            else if (snapshot.State is JobState.NeedsLink or JobState.NeedsAttention or JobState.Failed
                or JobState.Cancelled or JobState.Suspect or JobState.Paused or JobState.Completed)
            {
                if (ready.TrySetResult(false)) reason = TransferReasonCode(snapshot.Reason);
            }
        }
        void InspectProgress(IReadOnlyList<JobSnapshot> snapshots)
        {
            foreach (JobSnapshot snapshot in snapshots) Inspect(snapshot);
        }

        engine.JobChanged += Inspect;
        engine.Progress += InspectProgress;
        try
        {
            if (engine.Snapshot(id) is not { } current) return (false, "unavailable");
            Inspect(current);
            // Queued downloads can wait indefinitely. Keep Chrome running if VESPER
            // cannot confirm receipt before this request returns.
            if (!startNow && !staged)
                return ready.Task.IsCompletedSuccessfully && ready.Task.Result ? (true, null) : (false, reason ?? "queued");
            try { return await ready.Task.WaitAsync(TimeSpan.FromSeconds(8), ct) ? (true, null) : (false, reason ?? "unavailable"); }
            catch (TimeoutException)
            {
                // Still waiting for a free download slot, or the server has not answered yet.
                return (false, engine.Snapshot(id)?.State == JobState.Queued ? "busy" : "slow");
            }
        }
        finally
        {
            engine.JobChanged -= Inspect;
            engine.Progress -= InspectProgress;
        }
    }

    // Engine reasons are short lowercase codes such as "auth" or "browser-fallback". Anything else is not passed on.
    private static string TransferReasonCode(string reason) =>
        reason.Length is > 0 and <= 32 && reason.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
            ? reason : "unavailable";

    private async Task<BridgeResponse> BrowserTransferAsync(BridgeRequest request, CancellationToken ct)
    {
        string id = request.TransferId!;
        if (request.Operation == "accept" && !await engine.AcceptBrowserTransferAsync(id, ct))
            return BridgeResponse.Fail(request.Id, "unavailable", "VESPER could not take over this download.");
        if (request.Operation == "abandon") engine.AbandonBrowserTransfer(id);

        bool accepted = false;
        string State()
        {
            JobSnapshot? snapshot = engine.BrowserTransferSnapshot(id);
            accepted = snapshot is { IsUnacceptedBrowserCapture: false };
            if (snapshot?.State == JobState.Cancelled && engine.BrowserTransferIsRunning(id)) return "stopping";
            string current = BrowserTransferState(snapshot);
            if (request.Operation == "status" && current == "active" && snapshot is { IsUnacceptedBrowserCapture: true })
                return "staged";
            if (current != "complete") return current;
            if (snapshot is not { FinalPath: { } path, TotalBytes: long expected }) return "failed";
            FileCheck file = PathSafety.Inspect(path);
            return file is { Exists: true, IsDirectory: false, IsReparsePoint: false, IsCloudPlaceholder: false }
                && file.Length == expected ? "complete" : "failed";
        }
        string state = State();
        if (request.Operation == "watch" && state == "active")
        {
            var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Guid? jobId = engine.BrowserTransferSnapshot(id)?.Id;
            void Changed(JobSnapshot snapshot)
            {
                if (snapshot.Id == jobId && BrowserTransferState(snapshot) != "active") terminal.TrySetResult();
            }
            void Removed(Guid removed) { if (removed == jobId) terminal.TrySetResult(); }
            engine.JobChanged += Changed;
            engine.JobRemoved += Removed;
            try
            {
                if (State() == "active") await terminal.Task.WaitAsync(TimeSpan.FromSeconds(25), ct);
            }
            catch (TimeoutException) { }
            finally { engine.JobChanged -= Changed; engine.JobRemoved -= Removed; }
            state = State();
        }
        return BridgeResponse.Success(request.Id, data: BrowserReplyJson.Element(new BrowserTransferStatus(state, accepted), BrowserReplyJson.Default.BrowserTransferStatus));
    }

    private static string BrowserTransferState(JobSnapshot? snapshot) => snapshot switch
    {
        { State: JobState.Completed, FileMissing: false } => "complete",
        null or { State: JobState.Failed or JobState.Suspect or JobState.Cancelled or JobState.NeedsLink or JobState.NeedsAttention
            or JobState.Completed } => "failed",
        _ => "active"
    };

    /// <summary>Shows the compact Quick Download window on the UI thread and waits for the user's choice.</summary>
    private async Task<(QuickDownloadForm.Outcome Outcome, string Folder, IReadOnlySet<int> Selected,
        IReadOnlySet<int> TrustedChecksums)> ReviewBatchAsync(BridgeRequest request, string? siteFolder, CancellationToken ct)
    {
        var done = new TaskCompletionSource<(QuickDownloadForm.Outcome, string, IReadOnlySet<int>, IReadOnlySet<int>)>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.BeginInvoke(() =>
        {
            if (ct.IsCancellationRequested) { done.TrySetCanceled(ct); return; }
            try
            {
                owner.ShowFromTray();
                VesperPreferences formPreferences = preferences().Clone();
                if (siteFolder is not null) formPreferences.DefaultFolder = siteFolder;
                using var form = new BatchReviewForm(formPreferences, request.Items);
                using var registration = ActivateReview(form, ct);
                form.ShowDialog(owner);
                done.TrySetResult((form.Result, form.Destination, form.SelectedIndices, form.TrustedChecksumIndices));
            }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        return await done.Task.WaitAsync(ct);
    }

    private async Task<(QuickDownloadForm.Outcome, string)> AskUserAsync(BridgeRequest request, string? siteFolder, CancellationToken ct)
    {
        BridgeItem first = request.Items[0];
        string title, detail;
        long? size = null;

        if (request.Items.Count == 1)
        {
            title = first.FileName ?? FileNames.FromUrl(new Uri(first.Url));
            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeTimeout.CancelAfter(TimeSpan.FromSeconds(8));
            MediaProbeResult probe = await engine.ProbeMediaAsync(first.Url, probeTimeout.Token);
            size = probe.ContentLength;
            detail = DescribeProbe(probe);
        }
        else
        {
            title = $"{request.Items.Count} files";
            detail = "Sent from your browser";
        }

        var done = new TaskCompletionSource<(QuickDownloadForm.Outcome, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.BeginInvoke(() =>
        {
            if (ct.IsCancellationRequested) { done.TrySetCanceled(ct); return; }
            try
            {
                owner.ShowFromTray();
                VesperPreferences formPreferences = preferences().Clone();
                if (siteFolder is not null) formPreferences.DefaultFolder = siteFolder;
                using var form = new QuickDownloadForm(formPreferences, title, detail, size);
                using var registration = ActivateReview(form, ct);
                form.ShowDialog(owner);
                done.TrySetResult((form.Result, form.Destination));
            }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        return await done.Task.WaitAsync(ct);
    }

    private static CancellationTokenRegistration ActivateReview(Form form, CancellationToken ct)
    {
        form.Shown += (_, _) =>
        {
            if (ct.IsCancellationRequested) form.BeginInvoke(() => form.Close());
            else form.Activate();
        };
        return ct.Register(() =>
        {
            if (!form.IsDisposed && form.IsHandleCreated)
                try { form.BeginInvoke(() => form.Close()); } catch (InvalidOperationException) { }
        });
    }

    private static string DescribeProbe(MediaProbeResult probe)
    {
        var parts = new List<string>();
        string kind = probe.Kind switch { "hls-master" or "hls-media" => "HLS video", "direct" => FriendlyType(probe.ContentType), _ => "" };
        if (kind.Length > 0) parts.Add(kind);
        if (probe.ContentLength is long length) parts.Add(Formatting.Bytes(length));
        if (probe.DurationSeconds is double seconds) parts.Add(TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss"));
        if (probe.Kind is "unreachable" or "unsupported" or "invalid") parts.Add(probe.Message);
        return parts.Count == 0 ? "Details are not available until the download starts." : string.Join(" Â· ", parts);
    }

    private static string FriendlyType(string? mime) => mime switch
    {
        "video/mp4" => "MP4 video", "video/webm" => "WebM video", "audio/mpeg" => "MP3 audio", "audio/mp4" => "M4A audio",
        "application/zip" => "ZIP archive", "application/pdf" => "PDF document", null => "", _ => mime
    };
}
// No credentials or media plans retained here. One active desktop-owned review,
// plus a bounded in-process receipt history. Status cannot create a job.
internal sealed class MediaReviewReceipts
{
    private readonly object _gate = new();
    private readonly Dictionary<string, BridgeResponse> _finished = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private string? _active;
    private BridgeResponse? _state;
    private TaskCompletionSource<BridgeResponse>? _opening;

    internal bool TryBegin(string id, out BridgeResponse reply)
    {
        lock (_gate)
        {
            if (_finished.TryGetValue(id, out reply!)) return false;
            if (_active is not null)
            {
                reply = _active == id ? _state! : BridgeResponse.Fail(id, "review-busy", "Finish the open desktop media review first.");
                return false;
            }
            _active = id;
            _state = reply = BridgeResponse.Fail(id, "review-pending", "The desktop media review is opening.");
            _opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    internal BridgeResponse Status(string id)
    {
        lock (_gate)
            return _active == id ? _state!
                : _finished.TryGetValue(id, out var reply) ? reply
                : BridgeResponse.Fail(id, "review-unknown", "No current review receipt. Check VESPER before retrying.");
    }

    internal Task<BridgeResponse> WaitForOpeningAsync(string id, CancellationToken ct)
    {
        lock (_gate)
            return _active == id ? _opening!.Task.WaitAsync(ct) : Task.FromResult(Status(id));
    }

    internal void Opened(string id)
    {
        lock (_gate)
        {
            if (_active != id) return;
            _state = BridgeResponse.Success(id, "Continue in the desktop media review.") with { Code = "review-opened" };
            _opening!.TrySetResult(_state);
        }
    }

    internal void Preparing(string id)
    {
        lock (_gate)
            if (_active == id)
                _state = BridgeResponse.Success(id, "VESPER is submitting the selected media.") with { Code = "review-submitting" };
    }

    internal void Finish(string id, BridgeResponse result)
    {
        lock (_gate)
        {
            if (_active != id) return;
            _opening!.TrySetResult(result);
            _finished[id] = result;
            _order.Enqueue(id);
            while (_order.Count > 32) _finished.Remove(_order.Dequeue());
            _active = null;
            _state = null;
            _opening = null;
        }
    }
}
