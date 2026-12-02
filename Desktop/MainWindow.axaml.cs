using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Vesper.Engine;

namespace VESPER;

internal sealed partial class MainWindow : Window
{
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly DownloadEngine? _engine;
    private readonly VesperPreferences _preferences;
    private readonly DownloadCommands? _commands;
    private readonly BrowserBridgeHandler? _browser;
    private readonly BridgeServer? _bridge;
    private readonly CancellationTokenSource _closing = new();
    private readonly Dictionary<Guid, DownloadItem> _rows = [];
    private readonly Dictionary<(string Profile, string Id), DownloadItem> _browserRows = [];
    private readonly Lock _inboxLock = new();
    private Dictionary<Guid, JobSnapshot?> _inbox = [];
    private bool _flushPosted;
    private bool _unfinishedWorkArrived;
    private readonly Lock _refreshLock = new();
    private readonly HashSet<Task> _refreshes = [];
    private TrayIcon? _tray;
    private bool _initialized;
    private bool _updatingSelection;
    private bool? _selectAllState;
    private bool _exiting;
    private bool _refreshClosing;
    private int _released;
    private string? _lastClipboard;
    private Action? _noticeAction;
    private (DownloadItem Item, Point Start)? _fileDrag;
    private VesperDialog? _completionPrompt;
    private readonly DispatcherTimer _diskForecastTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private Dictionary<string, long?> _availableDiskSpace = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastDiskProbeUtc = DateTime.MinValue;
    private bool _diskProbeRunning;

    internal bool HasTray => _tray is not null;

    internal MainWindow(IClassicDesktopStyleApplicationLifetime desktop, VesperPreferences preferences, DownloadEngine? engine)
    {
        _desktop = desktop;
        _preferences = preferences;
        _engine = engine;
        InitializeComponent();
        Icon = App.Icon();
        Filter.ItemsSource = new[] { "Everything", "Downloading", "Paused", "Queued", "Completed", "Needs attention" };
        Sort.ItemsSource = new[] { "Newest first", "Name", "Size", "Status" };
        Filter.SelectedIndex = Sort.SelectedIndex = 0;
        Downloads.ContextRequested += OpenRowMenu;
        Downloads.AddHandler(PointerPressedEvent, PrepareFileDrag, RoutingStrategies.Tunnel);
        Downloads.AddHandler(PointerMovedEvent, StartFileDrag, RoutingStrategies.Tunnel);
        Downloads.AddHandler(PointerReleasedEvent, (_, _) => _fileDrag = null, RoutingStrategies.Tunnel);
        Downloads.AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
        {
            if (e.Source is not ScrollViewer viewport || viewport.Viewport.Width <= 0) return;
            double gutter = Math.Max(0, Downloads.Bounds.Width - viewport.Viewport.Width);
            DownloadColumns.Margin = new Thickness(0, 0, gutter, 0);
        });
        QueueMenu.ContextRequested += (_, e) => { OpenQueueMenu(); e.Handled = true; };
        SizeChanged += (_, e) => SearchFrame.Width = Math.Max(0, Math.Min(e.NewSize.Width / 2, e.NewSize.Width - 402));
        SearchFrame.Width = 473;
        AddHandler(KeyDownEvent, HandleWindowKeys, RoutingStrategies.Tunnel);
        NoticeAction.Click += (_, _) => _noticeAction?.Invoke();
        _diskForecastTimer.Tick += (_, _) => _ = RefreshDiskSpaceAsync();
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        Closing += HandleClosing;
        Opened += (_, _) => ApplyAppearance();
        Activated += async (_, _) => await ActivatedAsync();
        if (Application.Current is { } app) app.ActualThemeVariantChanged += OnThemeVariantChanged;
        _initialized = true;

        if (engine is not null)
        {
            _commands = new DownloadCommands(this, engine, preferences);
            // Subscribe first so changes racing the initial snapshot reach the inbox.
            engine.JobChanged += EngineChanged;
            engine.JobRemoved += EngineRemoved;
            engine.Progress += TransferProgress;
            engine.ActivityChanged += ActivityChanged;
            foreach (JobSnapshot snapshot in engine.Snapshots())
                if (!snapshot.IsUnacceptedBrowserCapture) _rows.Add(snapshot.Id, DownloadItem.From(snapshot));
            ActivityChanged(engine.Snapshots().Any(IsTransferActive));

            if (OperatingSystem.IsWindows()) BuildTray();
            else _ = BuildLinuxTrayAsync();
            _browser = new BrowserBridgeHandler(this, engine, () => preferences);
            try
            {
                _bridge = new BridgeServer(BridgePipe.NameForCurrentUser(), _browser.HandleAsync,
                    HandleSetupExitRequestAsync, SetupExitResponseWritten);
                _bridge.Start();
            }
            catch (IOException ex) { Notify("Browser integration", ex.Message); }
        }
        RefreshList();
    }

    internal void BeginInvoke(Action action) => Dispatcher.UIThread.Post(action);
    internal void RequestShow() => BeginInvoke(ShowFromTray);

    internal void ShowFromTray()
    {
        if (_exiting) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        _browser?.WakeBrowserActivity();
    }

    private async Task BuildLinuxTrayAsync()
    {
        bool supported = await Task.Run(DesktopPlatform.SupportsTray);
        if (supported && !_exiting) BuildTray();
    }

    private void BuildTray()
    {
        var open = new NativeMenuItem("Open VESPER");
        var exit = new NativeMenuItem("Exit");
        open.Click += (_, _) => ShowFromTray();
        exit.Click += async (_, _) => await RequestExit();
        var menu = new NativeMenu();
        menu.Items.Add(open);
        menu.Items.Add(exit);
        var tray = new TrayIcon { ToolTipText = "VESPER", Icon = Icon, Menu = menu, IsVisible = true };
        tray.Clicked += (_, _) => ShowFromTray();
        if (Application.Current is { } app) TrayIcon.SetIcons(app, new TrayIcons { tray });
        _tray = tray;
    }

    private void HandleClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_exiting || e.CloseReason != WindowCloseReason.WindowClosing) return;
        e.Cancel = true;
        if (_preferences.CloseToTray && HasTray) Hide();
        else Dispatcher.UIThread.Post(async () => await RequestExit());
    }

    private async Task RequestExit()
    {
        if (_exiting) return;
        ShowFromTray();
        if (await ConfirmExit(_closing.Token)) Exit();
    }

    private Task<bool> ConfirmExit(CancellationToken ct)
    {
        bool active = _engine?.Snapshots().Any(IsTransferActive) == true;
        return active
            ? Dialogs.Confirm(this, "Exit VESPER", "Active transfers will pause. Saved progress can resume when VESPER starts again.", "Exit", ct)
            : Task.FromResult(true);
    }

    private static bool IsTransferActive(JobSnapshot row) => row.State is JobState.Downloading or JobState.Resolving
        or JobState.Finalizing or JobState.Converting or JobState.Verifying;

    private void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        _desktop.Shutdown();
    }

    internal async Task<string?> HandleSetupExitRequestAsync(string json, CancellationToken ct)
    {
        if (!Vesper.Shared.SetupExitProtocol.TryReadRequest(json, out string id)) return null;
        bool accepted;
        try
        {
            accepted = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (_exiting) return true;
                if (_engine?.Snapshots().Any(IsTransferActive) == true) ShowFromTray();
                return await ConfirmExit(ct);
            }, DispatcherPriority.Normal, ct).GetTask().Unwrap();
        }
        catch (OperationCanceledException) { accepted = false; }
        return Vesper.Shared.SetupExitProtocol.CreateResponse(id, accepted);
    }

    internal void SetupExitResponseWritten() => BeginInvoke(Exit);

    internal void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0) return;
        _exiting = true;
        if (_engine is not null)
        {
            _engine.JobChanged -= EngineChanged;
            _engine.JobRemoved -= EngineRemoved;
            _engine.Progress -= TransferProgress;
            _engine.ActivityChanged -= ActivityChanged;
        }
        Task[] refreshes;
        lock (_refreshLock)
        {
            _refreshClosing = true;
            refreshes = [.. _refreshes];
        }
        _closing.Cancel();
        _diskForecastTimer.Stop();
        if (Application.Current is { } app) app.ActualThemeVariantChanged -= OnThemeVariantChanged;
        _browser?.CloseBrowserActivity();
        Task drained = Task.WhenAll([.. refreshes, _bridge?.StopAsync() ?? Task.CompletedTask]);
        try { drained.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException ex) { Trace.WriteLine(ex.Message, "VESPER shutdown"); }
        if (drained.IsCompleted) _browser?.CloseResolver();
        else _ = drained.ContinueWith(_ => _browser?.CloseResolver(), TaskScheduler.Default);
        EngineHost.StopNetworkCostMonitoring();
        _engine?.Dispose();
        _closing.Dispose();
        _tray?.Dispose();
        EngineHost.HoldAwake(false);
    }

    private async Task ActivatedAsync()
    {
        if (_engine is null || _exiting) return;
        _ = _engine.RefreshAvailabilityAsync();
        _engine.WakeWaiting(includeRetry: false);
        if (!_preferences.WatchClipboard || Clipboard is null) return;
        try
        {
            string? text = (await Clipboard.TryGetTextAsync())?.Trim();
            if (string.IsNullOrEmpty(text) || text == _lastClipboard || text.Contains('\n')
                || !UrlPolicy.TryParse(text, out Uri uri, out _)) return;
            _lastClipboard = text;
            if (Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".zip" or ".rar" or ".7z" or ".iso" or ".exe"
                or ".msi" or ".mp4" or ".mkv" or ".webm" or ".mp3" or ".flac" or ".pdf" or ".m3u8" or ".epub")
                Notify("Link copied", FileNames.FromUrl(uri), "Add download", () => _ = AddDownloadAsync(text));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Runtime.InteropServices.ExternalException)
        { Trace.WriteLine(ex.Message, "VESPER clipboard"); }
    }

    private void ActivityChanged(bool active) =>
        BeginInvoke(() => { if (!_exiting) EngineHost.HoldAwake(active && _preferences.PreventSleep); });

    private void EngineChanged(JobSnapshot snapshot)
    {
        Enqueue(snapshot.Id, snapshot);
        if (_engine is null) return;
        lock (_refreshLock)
        {
            if (_refreshClosing || !MediaSourceRescue.ShouldTryAutomatically(snapshot)) return;
            Task refresh = Task.Run(() => AutoRefreshAsync(_engine, snapshot, _closing.Token));
            _refreshes.Add(refresh);
            _ = refresh.ContinueWith(task => { lock (_refreshLock) _refreshes.Remove(task); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static async Task AutoRefreshAsync(DownloadEngine engine, JobSnapshot job, CancellationToken stop)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(60 + job.CommittedBytes / (4d * 1024 * 1024), 60, 600)));
            await MediaSourceRescue.RefreshAutomaticallyAsync(engine, job,
                EngineHost.MediaNetwork(options: engine.Options), timeout.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { Trace.WriteLine(ex.Message, "Automatic link refresh"); }
    }

    private void EngineRemoved(Guid id)
    {
        MediaSourceRescue.ForgetAutomaticAttempt(id);
        Enqueue(id, null);
    }

    private void TransferProgress(IReadOnlyList<JobSnapshot> batch)
    {
        lock (_inboxLock)
        {
            foreach (JobSnapshot snapshot in batch)
            {
                // A pending removal or state transition wins over a progress sample.
                if (!_inbox.TryGetValue(snapshot.Id, out var pending)
                    || pending is not null && pending.State == snapshot.State)
                    _inbox[snapshot.Id] = snapshot;
            }
            PostFlush();
        }
    }

    private void Enqueue(Guid id, JobSnapshot? snapshot)
    {
        lock (_inboxLock)
        {
            if (snapshot is not null && IsUnfinished(snapshot)) _unfinishedWorkArrived = true;
            _inbox[id] = snapshot;
            PostFlush();
        }
    }

    private void PostFlush()
    {
        if (_flushPosted) return;
        _flushPosted = true;
        Dispatcher.UIThread.Post(Flush, DispatcherPriority.Background);
    }

    private void Flush()
    {
        Dictionary<Guid, JobSnapshot?> changes;
        bool unfinished;
        lock (_inboxLock)
        {
            changes = _inbox;
            _inbox = [];
            _flushPosted = false;
            unfinished = _unfinishedWorkArrived;
            _unfinishedWorkArrived = false;
        }
        if (_exiting) return;
        bool cancelledPrompt = unfinished && _completionPrompt is not null;
        if (cancelledPrompt) _completionPrompt?.Close();
        bool structural = false;
        bool terminated = false;
        string search = Search.Text?.Trim() ?? "";
        foreach (var (id, snapshot) in changes)
        {
            if (snapshot is null || snapshot.IsUnacceptedBrowserCapture)
            {
                structural |= _rows.Remove(id);
                continue;
            }
            if (!_rows.TryGetValue(id, out var row))
            {
                _rows[id] = row = DownloadItem.From(snapshot);
                structural = true;
                if (row.Status == JobStatus.Completed) Announce(row);
                terminated |= IsTermination(snapshot);
                continue;
            }
            var state = row.Status;
            bool matched = row.MatchesSearch(search);
            string name = row.Name;
            long size = row.SizeBytes;
            row.UpdateFrom(snapshot);
            structural |= state != row.Status || name != row.Name || matched != row.MatchesSearch(search)
                || Sort.SelectedIndex == 2 && size != row.SizeBytes;
            if (state != row.Status)
            {
                Announce(row);
                terminated |= IsTermination(snapshot);
            }
        }
        if (structural) RefreshList();
        else UpdateSummary();
        if (terminated && !cancelledPrompt) _ = QueueFinishedAsync();
    }

    private void Announce(DownloadItem item)
    {
        if (item.Status == JobStatus.Completed && _preferences.NotifyOnFinish)
        {
            Notify("Download finished", item.Name, "Details", () => ShowNoticeDetails(item), Glyph.Check);
            if (!IsActiveWindow()) DesktopPlatform.SendNotification("Download finished", item.Name);
            if (_preferences.PlayCompletionSound) DesktopPlatform.PlayCompletionSound();
            if (_preferences.FlashTaskbarOnCompletion && IsVisible && !IsActiveWindow()) DesktopPlatform.RequestAttention(this);
        }
        else if (item.Status is JobStatus.NeedsLink or JobStatus.NeedsAttention or JobStatus.Failed or JobStatus.Suspect)
        {
            Notify(item.StatusText, item.Name, "Details", () => ShowNoticeDetails(item), Glyph.Warning);
            if (_preferences.NotifyOnFinish && !IsActiveWindow()) DesktopPlatform.SendNotification(item.StatusText, item.Name);
        }
    }

    private bool IsActiveWindow() => IsActive;
    private static bool IsUnfinished(JobSnapshot row) => row.Kind != JobKind.BrowserFile && !row.IsUnacceptedBrowserCapture
        && row.State is not (JobState.Completed or JobState.Cancelled);
    private static bool IsTermination(JobSnapshot row) => row.Kind != JobKind.BrowserFile && !row.IsUnacceptedBrowserCapture
        && row.State is JobState.Completed or JobState.Cancelled;

    private async Task QueueFinishedAsync()
    {
        if (_engine is null || _completionPrompt is not null || _engine.Snapshots().Any(IsUnfinished)) return;
        if (_preferences.OpenFolderWhenQueueFinishes && _rows.Values.Select(row => row.Snapshot)
            .OfType<JobSnapshot>().Where(row => row.State == JobState.Completed && row.Kind != JobKind.BrowserFile)
            .OrderByDescending(row => row.CompletedUtc).FirstOrDefault() is { } last)
            _commands?.ShowFolder(last);
        if (!_preferences.SleepWhenQueueFinishes && !_preferences.ShutdownWhenQueueFinishes) return;
        ShowFromTray();
        var prompt = new VesperDialog("Queue finished", 540, 270);
        var countdown = Dialogs.Text("Choose a power action within 60 seconds.");
        prompt.Body.Children.Add(countdown);
        prompt.Footer.Children.Add(prompt.CancelButton("Keep running"));
        if (_preferences.SleepWhenQueueFinishes) prompt.Footer.Children.Add(Dialogs.Button("Sleep", () => prompt.Close("sleep")));
        if (_preferences.ShutdownWhenQueueFinishes) prompt.Footer.Children.Add(Dialogs.Button("Shut down", () => prompt.Close("shutdown")));
        int seconds = 60;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (--seconds == 0) prompt.Close();
            else countdown.Text = $"Choose a power action within {seconds} seconds.";
        };
        _completionPrompt = prompt;
        timer.Start();
        try
        {
            string? action = await prompt.ShowDialog<string?>(this);
            if (_exiting || action is null || _engine.Snapshots().Any(IsUnfinished)) return;
            lock (_inboxLock) { if (_unfinishedWorkArrived) return; }
            if (!(action == "sleep" ? EngineHost.SleepComputer() : EngineHost.ShutdownComputer()))
                Notify("Queue finished", "The system declined the requested power action.");
        }
        finally { timer.Stop(); _completionPrompt = null; }
    }

    internal async Task<bool> ApplyBrowserActivityAsync(BrowserActivity activity, CancellationToken ct, bool reconcile = true)
    {
        try { return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_exiting) return false;
            if (reconcile)
            {
                var current = activity.Files.Select(file => file.Id).ToHashSet(StringComparer.Ordinal);
                RemoveBrowserRows(key => key.Profile == activity.Profile && !current.Contains(key.Id));
            }
            bool structural = false;
            foreach (BrowserActiveFile file in activity.Files)
            {
                var key = (activity.Profile, file.Id);
                if (!_browserRows.TryGetValue(key, out var row))
                {
                    _browserRows[key] = row = new() { Id = Guid.NewGuid() };
                    _rows.Add(row.Id, row);
                    structural = true;
                }
                if (row.BrowserFile == file) continue;
                var previous = (row.Status, row.Name, row.SizeBytes);
                row.UpdateFromBrowser(activity.Profile, file);
                structural |= previous != (row.Status, row.Name, row.SizeBytes);
            }
            if (structural) RefreshList();
            else UpdateSummary();
            return IsVisible && WindowState != WindowState.Minimized;
        }, DispatcherPriority.Normal, ct).GetTask().WaitAsync(TimeSpan.FromSeconds(3), ct); }
        catch (TimeoutException) { return false; }
    }

    internal void ClearBrowserActivity(string profile) => BeginInvoke(() => RemoveBrowserRows(key => key.Profile == profile));
    internal void FinishBrowserActivity(string id) => BeginInvoke(() => RemoveBrowserRows(key => key.Id == id));

    private void RemoveBrowserRows(Func<(string Profile, string Id), bool> matches)
    {
        var removed = _browserRows.Keys.Where(matches).ToArray();
        foreach (var key in removed)
            if (_browserRows.Remove(key, out var row)) _rows.Remove(row.Id);
        if (removed.Length > 0 && !_exiting) RefreshList();
    }

    private void ApplyAppearance()
    {
        App.ApplyAppearance(_preferences);
        Resources["VesperRowHeight"] = _preferences.Density switch
        {
            Density.ExtraCompact => 34d, Density.Comfortable => 58d, Density.Gallery => 84d, _ => 46d
        };
        bool botanical = App.ShowsBotanicalArt;
        BrandButterfly.Source = botanical ? BotanicalArtwork.Butterfly : null;
        MastArt.IsVisible = FooterArt.IsVisible = EmptyArt.IsVisible = botanical;
        if (botanical && EmptyQueue.IsVisible) EmptyArt.Source ??= BotanicalArtwork.Hero;
        FooterArt.InvalidateVisual();
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e)
    {
        FooterArt.InvalidateVisual();
    }

    private void RefreshList()
    {
        if (!_initialized) return;
        string search = Search.Text?.Trim() ?? "";
        var selected = Selected().Select(row => row.Id).ToHashSet();
        var eligible = _rows.Values.Where(row => (_preferences.ShowMissingCompleted || row.Status != JobStatus.Missing)
            && row.MatchesSearch(search) && Filter.SelectedIndex switch
            {
                1 => row.Status is JobStatus.Downloading or JobStatus.Resolving or JobStatus.Processing or JobStatus.Converting or JobStatus.Verifying,
                2 => row.Status == JobStatus.Paused,
                3 => row.Status is JobStatus.Queued or JobStatus.Waiting or JobStatus.WaitingRetry,
                4 => row.Status is JobStatus.Completed or JobStatus.Missing,
                5 => row.Status is JobStatus.NeedsAttention or JobStatus.NeedsLink or JobStatus.Suspect or JobStatus.Failed,
                _ => true
            });
        var sorted = Sort.SelectedIndex switch
        {
            1 => eligible.OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase),
            2 => eligible.OrderByDescending(row => row.SizeBytes),
            3 => eligible.OrderBy(row => row.Status),
            _ => eligible.OrderByDescending(row => row.CreatedUtc)
        };
        DownloadItem[] rows = sorted.ToArray();
        var visibleIds = rows.Select(row => row.Id).ToHashSet();
        selected.IntersectWith(visibleIds);
        foreach (DownloadItem row in _rows.Values)
            row.IsSelected = selected.Contains(row.Id);
        if (Downloads.ItemsSource is not DownloadItem[] previous || !rows.AsSpan().SequenceEqual(previous))
        {
            _updatingSelection = true;
            try
            {
                Downloads.ItemsSource = rows;
                if (selected.Count > 0)
                    for (int i = 0; i < rows.Length; i++)
                        if (selected.Contains(rows[i].Id)) Downloads.Selection.Select(i);
            }
            finally { _updatingSelection = false; }
        }
        EmptyQueue.IsVisible = rows.Length == 0;
        if (EmptyQueue.IsVisible && App.ShowsBotanicalArt) EmptyArt.Source ??= BotanicalArtwork.Hero;
        EmptyTitle.Text = _rows.Count == 0 ? "No downloads yet" : "No matching downloads";
        EmptyDetail.Text = _rows.Count == 0 ? "Add a link or send one from your browser." : "Change the search or filter to see more downloads.";
        UpdateSelectionUi();
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int active = 0, queued = 0, attention = 0;
        double speed = 0;
        foreach (DownloadItem row in _rows.Values)
        {
            if (row.Status is JobStatus.Downloading or JobStatus.Resolving) active++;
            if (row.Status is JobStatus.Queued or JobStatus.Waiting or JobStatus.WaitingRetry) queued++;
            if (row.Status is JobStatus.NeedsAttention or JobStatus.NeedsLink or JobStatus.Failed or JobStatus.Suspect) attention++;
            if (row.Snapshot is { State: JobState.Downloading } snapshot) speed += snapshot.SpeedBytesPerSecond;
        }
        var parts = new List<string>();
        if (active > 0) parts.Add($"{active} downloading");
        if (queued > 0) parts.Add($"{queued} queued");
        if (attention > 0) parts.Add($"{attention} need attention");
        if (parts.Count == 0)
        {
            int count = _preferences.ShowMissingCompleted ? _rows.Count : _rows.Values.Count(row => row.Status != JobStatus.Missing);
            if (count > 0) parts.Add($"{count} download{(count == 1 ? "" : "s")}");
        }
        if (speed > 0) parts.Add("↓ " + Formatting.Rate(speed));
        JobSnapshot[] pending = _rows.Values.Select(row => row.Snapshot).OfType<JobSnapshot>()
            .Where(QueueDiskForecast.IsPending).ToArray();
        if (_engine is not null && pending.Length > 0)
        {
            _diskForecastTimer.Start();
            if (!_diskProbeRunning && DateTime.UtcNow - _lastDiskProbeUtc >= TimeSpan.FromMinutes(1))
                _ = RefreshDiskSpaceAsync(pending);
        }
        else
        {
            _diskForecastTimer.Stop();
            _availableDiskSpace.Clear();
            _lastDiskProbeUtc = DateTime.MinValue;
        }
        DiskForecastVolume[] lowSpace = QueueDiskForecast.Calculate(pending, _availableDiskSpace,
            _engine?.Options.FreeSpaceReserve ?? 0).Where(volume => volume.IsShort).ToArray();
        if (lowSpace.Length > 0) parts.Add(QueueDiskForecast.Summary(lowSpace));
        string details = QueueDiskForecast.Details(lowSpace);
        ToolTip.SetTip(Summary, details);
        bool hasWarning = Summary.Classes.Contains("warning");
        if (lowSpace.Length > 0 && !hasWarning) Summary.Classes.Add("warning");
        else if (lowSpace.Length == 0 && hasWarning) Summary.Classes.Remove("warning");
        string summary = string.Join("    |    ", parts);
        if (Summary.Text != summary) Summary.Text = summary;
    }

    private async Task RefreshDiskSpaceAsync(JobSnapshot[]? pending = null)
    {
        if (_engine is null || _diskProbeRunning || _exiting) return;
        pending ??= _rows.Values.Select(row => row.Snapshot).OfType<JobSnapshot>()
            .Where(QueueDiskForecast.IsPending).ToArray();
        string[] roots = QueueDiskForecast.VolumeRoots(pending);
        if (roots.Length == 0)
        {
            _lastDiskProbeUtc = DateTime.UtcNow;
            return;
        }

        _diskProbeRunning = true;
        try
        {
            IReadOnlyDictionary<string, long?> free = await Task.Run(() => QueueDiskForecast.ReadAvailable(roots));
            if (!_exiting) _availableDiskSpace = new Dictionary<string, long?>(free, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or System.Security.SecurityException)
        {
            _availableDiskSpace = roots.ToDictionary(root => root, _ => (long?)null, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _diskProbeRunning = false;
            _lastDiskProbeUtc = DateTime.UtcNow;
        }

        if (!_exiting) UpdateSummary();
    }

    internal void Notify(string title, string detail, string? actionLabel = null, Action? action = null, Glyph symbol = Glyph.Info)
    {
        NoticeIcon.Symbol = symbol;
        NoticeTitle.Text = title;
        NoticeText.Text = detail;
        ToolTip.SetTip(NoticeText, detail);
        NoticePanel.IsVisible = true;
        NoticeAction.Content = actionLabel;
        NoticeAction.IsVisible = action is not null;
        _noticeAction = action;
    }

    private void ShowNoticeDetails(DownloadItem item)
    {
        NoticePanel.IsVisible = false;
        ShowFromTray();
        Reveal(item.Id);
        _ = OpenDetailsAsync(item);
    }

    private void Reveal(Guid id)
    {
        if (!_rows.TryGetValue(id, out var row)) return;
        Filter.SelectedIndex = 0;
        Search.Text = "";
        int index = Array.IndexOf(Downloads.ItemsSource as DownloadItem[] ?? [], row);
        if (index >= 0)
        {
            Downloads.ScrollIntoView(row);
            Downloads.UpdateLayout();
            Downloads.ContainerFromIndex(index)?.Focus();
        }
    }

    private DownloadItem[] Selected() => Downloads.SelectedItems?.OfType<DownloadItem>().ToArray() ?? [];
    private void FilterChanged(object? sender, RoutedEventArgs e) => RefreshList();

    private void SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_updatingSelection) UpdateSelectionUi();
    }

    private void RowSelectionClicked(object? sender, RoutedEventArgs e)
    {
        if (_updatingSelection || sender is not CheckBox check || check.DataContext is not DownloadItem row) return;
        SetSelected(row, check.IsChecked == true);
    }

    private void SelectAllClicked(object? sender, RoutedEventArgs e)
    {
        if (!_updatingSelection) ChangeVisibleSelection(_selectAllState != true);
    }

    private void ClearSelectionClicked(object? sender, RoutedEventArgs e) => ClearSelectedRows();

    private void SetSelected(DownloadItem row, bool selected)
    {
        DownloadItem[] rows = Downloads.ItemsSource as DownloadItem[] ?? [];
        int index = Array.IndexOf(rows, row);
        if (index < 0) return;
        if (selected) Downloads.Selection.Select(index);
        else Downloads.Selection.Deselect(index);
    }

    private void SelectAllVisibleRows() => ChangeVisibleSelection(true);
    private void ClearSelectedRows() => ChangeVisibleSelection(false);

    private void ChangeVisibleSelection(bool selected)
    {
        if (!selected) Downloads.Selection.Clear();
        else if (Downloads.ItemCount > 0) Downloads.Selection.SelectRange(0, Downloads.ItemCount - 1);
    }

    private void UpdateSelectionUi()
    {
        DownloadItem[] rows = Downloads.ItemsSource as DownloadItem[] ?? [];
        DownloadItem[] selected = Selected();
        var selectedIds = selected.Select(row => row.Id).ToHashSet();
        foreach (DownloadItem row in rows) row.IsSelected = selectedIds.Contains(row.Id);

        bool hasSelection = selected.Length > 0;
        NormalTools.IsVisible = !hasSelection;
        SelectionBar.IsVisible = hasSelection;
        SelectedCount.Text = $"{selected.Length} selected";
        _updatingSelection = true;
        try
        {
            bool? checkState = false;
            if (rows.Length > 0 && selected.Length > 0)
                checkState = selected.Length == rows.Length ? true : null;
            _selectAllState = checkState;
            SelectAll.IsChecked = checkState;
        }
        finally { _updatingSelection = false; }
    }

    private void DismissNotice(object? sender, RoutedEventArgs e) { NoticePanel.IsVisible = false; _noticeAction = null; }
}
