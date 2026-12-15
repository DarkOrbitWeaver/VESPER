using Microsoft.Win32;
using Vesper.Engine;
using Vesper.Shared;

namespace VESPER;

public partial class Form1 : Form
{
    internal enum QueuePowerAction { None, Sleep, Shutdown }
    internal enum QueueActionResult { Skipped, Requested, Failed }

    internal sealed class QueueCompletionPrompt : VesperPopupForm
    {
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
        private readonly Label _countdown;
        private readonly VesperButton? _sleep;
        private readonly VesperButton? _shutdown;
        private readonly VesperButton _cancel;
        private readonly Action<QueueCompletionPrompt, QueuePowerAction> _completed;
        private int _secondsRemaining;
        private bool _finished;
        private QueuePowerAction _selectedAction;

        internal QueueCompletionPrompt(VesperPalette colors, int countdownSeconds, bool allowSleep, bool allowShutdown,
            Action<QueueCompletionPrompt, QueuePowerAction> completed)
        {
            if (countdownSeconds < 1) throw new ArgumentOutOfRangeException(nameof(countdownSeconds));
            if (!allowSleep && !allowShutdown) throw new ArgumentException("At least one power action must be enabled.");
            _secondsRemaining = countdownSeconds;
            _completed = completed;
            VesperWindowChrome.Brand(this);
            Text = "Queue completion action — VESPER";
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(500, 300 + VesperDialogChrome.HeaderHeight);
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9F);
            BackColor = colors.Surface;
            ForeColor = colors.Text;
            AccessibleRole = AccessibleRole.Dialog;

            var body = new Panel { Dock = DockStyle.Fill, BackColor = colors.Surface };
            var heading = SleepLabel("The download queue is finished", 12, colors, bold: true);
            heading.SetBounds(24, 20, 450, 30);
            string choices = allowSleep && allowShutdown ? "Sleep now or Shut down now"
                : allowSleep ? "Sleep now" : "Shut down now";
            var explanation = SleepLabel($"Choose {choices}. The prompt closes after {countdownSeconds} seconds without taking action.", 9, colors);
            explanation.SetBounds(24, 62, 450, 54);
            explanation.AutoEllipsis = false;
            _countdown = SleepLabel($"This prompt cancels in {countdownSeconds} seconds.", 9, colors, bold: true);
            _countdown.Name = "queueSleepCountdown";
            _countdown.AccessibleName = "Queue completion prompt countdown";
            _countdown.SetBounds(24, 128, 450, 25);
            AccessibleName = "Queue completion action prompt. " + _countdown.Text;
            var cancellationNote = SleepLabel("New downloads, disabled actions, or exiting VESPER cancels this prompt.", 8.5F, colors, muted: true);
            cancellationNote.SetBounds(24, 160, 450, 25);
            body.Controls.AddRange([heading, explanation, _countdown, cancellationNote]);

            var footer = new VesperPanel { Dock = DockStyle.Bottom, Height = 62, BackColor = colors.Surface };
            footer.Paint += (_, e) =>
            {
                using var pen = new Pen(colors.Divider);
                e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
            };
            if (allowSleep)
            {
                _sleep = SleepButton("Sleep now", 116, colors, primary: true, symbol: VesperIcon.Clock);
                _sleep.Click += (_, _) => Finish(QueuePowerAction.Sleep);
                footer.Controls.Add(_sleep);
            }
            if (allowShutdown)
            {
                _shutdown = SleepButton("Shut down now", 128, colors);
                _shutdown.Click += (_, _) => Finish(QueuePowerAction.Shutdown);
                footer.Controls.Add(_shutdown);
            }
            _cancel = SleepButton("Cancel", 88, colors);
            _cancel.Click += (_, _) => Finish(QueuePowerAction.None);
            footer.Controls.Add(_cancel);
            footer.Resize += (_, _) => LayoutFooter(footer);

            Controls.Add(body);
            Controls.Add(footer);
            VesperDialogChrome.Attach(this, "VESPER  /  Queue finished", colors, VesperIcon.Clock);
            StartPosition = FormStartPosition.CenterScreen;
            CancelButton = _cancel;
            FormClosing += (_, _) =>
            {
                if (_finished) return;
                _finished = true;
                _selectedAction = QueuePowerAction.None;
                _timer.Stop();
            };
            FormClosed += (_, _) =>
            {
                _timer.Stop();
                _timer.Dispose();
                _completed(this, _selectedAction);
            };
            _timer.Tick += (_, _) =>
            {
                _secondsRemaining--;
                if (_secondsRemaining <= 0)
                {
                    Finish(QueuePowerAction.None);
                    return;
                }
                _countdown.Text = $"This prompt cancels in {_secondsRemaining} seconds.";
                AccessibleName = "Queue completion action prompt. " + _countdown.Text;
            };
            Shown += (_, _) => _timer.Start();
            LayoutFooter(footer);
        }

        internal void Cancel() => Finish(QueuePowerAction.None);

        private void Finish(QueuePowerAction action)
        {
            if (_finished) return;
            _finished = true;
            _selectedAction = action;
            _timer.Stop();
            Close();
        }

        private static Label SleepLabel(string text, float size, VesperPalette colors, bool bold = false, bool muted = false) => new()
        {
            Text = text, AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = muted ? colors.Muted : colors.Text,
            Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular)
        };

        private static VesperButton SleepButton(string text, int width, VesperPalette colors,
            bool primary = false, VesperIcon symbol = VesperIcon.None)
        {
            var button = new VesperButton { Text = text, Width = width, Height = 34, Primary = primary, Symbol = symbol };
            button.ApplyPalette(colors);
            return button;
        }

        private void LayoutFooter(VesperPanel footer)
        {
            int scale = IsHandleCreated ? UiKit.Scale(this, 1) : 1;
            int right = footer.Width - 23 * scale;
            if (_sleep is not null)
            {
                _sleep.SetBounds(right - 116 * scale, 14 * scale, 116 * scale, 34 * scale);
                right = _sleep.Left - 8 * scale;
            }
            if (_shutdown is not null)
            {
                _shutdown.SetBounds(right - 128 * scale, 14 * scale, 128 * scale, 34 * scale);
                right = _shutdown.Left - 8 * scale;
            }
            _cancel.SetBounds(right - 88 * scale, 14 * scale, 88 * scale, 34 * scale);
        }
    }

    internal VesperPalette CurrentPalette => _colors;
    private readonly Dictionary<Guid, DownloadItem> _items = [];
    private List<DownloadItem>? _sortedFilterItems;
    private string? _sortedFilterOrder;
    private string? _sortedFilterMode;
    private bool _sortedFilterHidesMissing;
    private readonly Dictionary<string, DownloadItem> _browserItems = new(StringComparer.Ordinal);
    private readonly HashSet<string> _recentBrowserCompletions = new(StringComparer.Ordinal);
    private readonly VesperPreferences _prefs;
    private readonly DownloadEngine? _engine;
    private readonly object _refreshGate = new();
    private readonly CancellationTokenSource _refreshStop = new();
    private readonly HashSet<Task> _refreshTasks = [];
    private bool _refreshClosing;
    private readonly DownloadActions? _actions;
    private readonly Func<bool> _requestSleep;
    private readonly Func<bool> _requestShutdown;
    private readonly Func<bool> _hasActiveDownloads;
    private readonly Func<DialogResult> _confirmExitWithDownloads;
    private readonly ContextMenuStrip _rowMenu = new() { ShowImageMargin = true };
    private readonly Dictionary<string, ToolStripMenuItem> _menuCommands = [];
    private readonly Dictionary<ToolStripMenuItem, VesperIcon> _menuSymbols = [];
    private readonly List<ToolStripMenuItem> _rateOptions = [];
    private readonly List<(ToolStripMenuItem Item, JobPriority Priority)> _priorityOptions = [];
    private ToolStripMenuItem _bandwidthMenu = null!;
    private ToolStripMenuItem _priorityMenu = null!;
    private readonly ToolTip _tooltips = new() { InitialDelay = 450, ReshowDelay = 100 };
    private readonly System.Windows.Forms.Timer _diskForecastTimer = new() { Interval = 60_000 };
    private readonly System.Windows.Forms.Timer _announcementTimer = new() { Interval = 1_000 };
    private readonly System.Windows.Forms.Timer _searchDebounce = new() { Interval = 120 };
    private Dictionary<string, long?> _availableDiskSpace = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastDiskProbeUtc = DateTime.MinValue;
    private bool _diskProbeRunning;

    // Engine events arrive on worker threads. They are coalesced into one posted UI callback at a time.
    private readonly Dictionary<Guid, JobSnapshot?> _inbox = [];
    private readonly object _inboxLock = new();
    private bool _inboxQueued;

    private NotifyIcon? _tray;
    private readonly List<VesperNotice> _notices = [];
    private Rectangle _noticeWorkArea;
    private BridgeServer? _bridge;
    private BrowserBridgeHandler? _browserHandler;
    private DownloadItem? _menuTarget;
    private VesperPalette _colors;

    private readonly bool _startHidden;
    private bool _presentationSuspended;
    private bool _restoringPresentation;
    private Rectangle _mastArtworkArea;
    private BotanicalArt? _botanicalArt;
    private bool _allowVisible;
    private bool _exiting;
    private QueueCompletionPrompt? _completionPrompt;
    private bool _unfinishedWorkArrived;
    private string? _lastClipboard;
    private CancellationTokenSource? _historySearch;
    private DateTime _lastAvailabilityCheck = DateTime.MinValue;

    /// <summary>Visual Studio designer entry point. Never starts an engine.</summary>
    public Form1() : this(new VesperPreferences(), null, false) { }

    internal Form1(VesperPreferences preferences, DownloadEngine? engine, bool startHidden, bool botanicalPreview = false,
        Func<bool>? requestSleep = null, Func<bool>? hasActiveDownloads = null,
        Func<DialogResult>? confirmExitWithDownloads = null, Func<bool>? requestShutdown = null,
        string? bridgeName = null, Task<DownloadEngine>? pendingEngine = null, Action<DownloadEngine>? beforeAttach = null)
    {
        _prefs = preferences;
        // Handle creation can precede full control initialization. Its chrome
        // must use the selected palette rather than the field's light default.
        _colors = UiKit.Palette(_prefs);
        _requestSleep = requestSleep ?? EngineHost.SleepComputer;
        _requestShutdown = requestShutdown ?? EngineHost.ShutdownComputer;
        _hasActiveDownloads = hasActiveDownloads ?? (() => engine?.HasActiveJobs == true);
        _confirmExitWithDownloads = confirmExitWithDownloads ?? ConfirmExitWithDownloads;
        Disposed += (_, _) =>
        {
            _historySearch?.Cancel();
            CancelQueueCompletionPrompt();
            _browserHandler?.CloseBrowserActivity();
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _botanicalArt?.Dispose();
            _rowMenu.Dispose();
            _tooltips.Dispose();
            _diskForecastTimer.Dispose();
            _announcementTimer.Dispose();
            _searchDebounce.Dispose();
            foreach (VesperNotice notice in _notices) notice.Dispose();
            _notices.Clear();
        };
        _engine = engine;
        _startHidden = startHidden;
        _allowVisible = !startHidden;
        InitializeComponent();
        _presentationSuspended = startHidden && (engine is not null || pendingEngine is not null);
        _grid.SetPresentationSuspended(_presentationSuspended);
        _grid.LoadEmptyIllustration = () => _botanicalArt?.EmptyHero;
        _settings.TabIndex = 1;
        _footerLabel.AutoEllipsis = true;
        _footerLabel.AccessibleName = "Download status";
        _diskForecastTimer.Tick += (_, _) => _ = RefreshDiskSpaceAsync();
        _announcementTimer.Tick += (_, _) => FlushScreenReaderAnnouncement();
        Move += (_, _) => RememberNoticeMonitor();
        FormWindowState previousState = WindowState;
        Resize += (_, _) =>
        {
            RememberNoticeMonitor();
            if (previousState != WindowState)
            {
                _browserHandler?.WakeBrowserActivity();
                if (_engine is not null && !_restoringPresentation) SetPresentationSuspended(!Visible || WindowState == FormWindowState.Minimized);
            }
            previousState = WindowState;
        };
        VisibleChanged += (_, _) =>
        {
            RememberNoticeMonitor();
            _browserHandler?.WakeBrowserActivity();
            if (_engine is not null && !_restoringPresentation) SetPresentationSuspended(!Visible || WindowState == FormWindowState.Minimized);
        };
        HandleCreated += (_, _) =>
        {
            VesperWindowChrome.Apply(this, _colors);
            // Engine updates can arrive before the handle exists. PostToUi drops them then;
            // drain the coalesced snapshot once the UI can actually accept a callback.
            bool pending;
            lock (_inboxLock) pending = _inboxQueued;
            if (pending) DrainInbox();
            if (_engine is not null && !_torrentRestoreStarted) { _torrentRestoreStarted = true; InitSavedTorrents(); }
        };

        VesperWindowChrome.Brand(this);
        if (botanicalPreview)
        {
            _settings.Text = "Settings";
            _settings.Width = 104;
        }
        WireEvents();
        if (pendingEngine is not null)
        {
            // Complete the engine before any tray, browser bridge, or visible form
            // can expose a usable desktop. The worker does not own UI objects.
            try
            {
                engine = pendingEngine.GetAwaiter().GetResult();
                beforeAttach?.Invoke(engine);
            }
            catch { Dispose(); throw; }
            _engine = engine;
            if (IsHandleCreated && !_torrentRestoreStarted)
            {
                _torrentRestoreStarted = true;
                InitSavedTorrents();
            }
        }
        if (engine is not null) _actions = new DownloadActions(this, engine, () => _prefs);
        ApplyAppearance();
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        if (engine is null) return;

        AttachEngine(engine, bridgeName);
        RefreshList();
        if (startHidden) _ = Handle;   // the bridge and tray need a window handle even while hidden
    }

    // The form normally owns the engine once attached. If constructing the
    // desktop fails, join the single startup task and release any opened store.
    internal static Form1 StartWithEngine(VesperPreferences preferences, bool startHidden,
        Func<DownloadEngine> startEngine, Action<DownloadEngine>? beforeAttach = null, string? bridgeName = null)
    {
        Task<DownloadEngine> pending = Task.Run(startEngine);
        try { return new Form1(preferences, null, startHidden, bridgeName: bridgeName,
            pendingEngine: pending, beforeAttach: beforeAttach); }
        catch
        {
            try { pending.GetAwaiter().GetResult().Dispose(); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex.Message, "Startup cleanup"); }
            throw;
        }
    }

    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(_allowVisible && value);

    // engine wiring

    private void AttachEngine(DownloadEngine engine, string? bridgeName)
    {
        foreach (JobSnapshot snapshot in engine.Snapshots())
            if (!snapshot.IsUnacceptedBrowserCapture) _items[snapshot.Id] = DownloadItem.From(snapshot);

        engine.JobChanged += Enqueue;
        engine.JobChanged += snapshot => QueueAutomaticRefresh(engine, snapshot);
        engine.Progress += batch => { foreach (JobSnapshot s in batch) Enqueue(s); };
        engine.JobRemoved += id =>
        {
            MediaSourceRescue.ForgetAutomaticAttempt(id);
            EnqueueUpdate(id, null);
        };
        engine.ActivityChanged += active => PostToUi(() =>
        {
            EngineHost.HoldAwake((active || HasActiveTorrents()) && _prefs.PreventSleep);
            _ = SyncUnifiedBandwidthAndScheduleAsync();
        });

        BuildTray();
        _browserHandler = new BrowserBridgeHandler(this, engine, () => _prefs);
        try
        {
            if (!IsHandleCreated) _ = Handle;
            _bridge = new BridgeServer(bridgeName ?? BridgePipe.NameForCurrentUser(), _browserHandler.HandleAsync,
                HandleSetupExitRequestAsync, SetupExitResponseWritten);
            _bridge.Start();
        }
        catch (IOException ex)
        {
            VesperMessageBox.Show(this, "The browser connection could not be started: " + ex.Message + "\n\nDownloads from the VESPER window still work.",
                "Browser integration", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Activated += (_, _) => OnActivatedWindow();
    }

    private void PostToUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); }
        catch (InvalidOperationException) { /* the window is closing */ }
    }

    internal async Task<bool> ApplyBrowserActivityAsync(BrowserActivity activity, CancellationToken ct, bool reconcile = true)
    {
        if (IsDisposed || !IsHandleCreated) return false;
        var applied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        PostToUi(() =>
        {
            var current = activity.Files.Select(file => file.Id).ToHashSet(StringComparer.Ordinal);
            bool structure = reconcile
                && RemoveBrowserRows(item => item.BrowserProfile == activity.Profile && !current.Contains(item.BrowserFile!.Id));
            var changed = new List<Guid>();
            foreach (BrowserActiveFile file in activity.Files)
            {
                if (_recentBrowserCompletions.Contains(file.Id)) continue;
                if (!_browserItems.TryGetValue(file.Id, out var row))
                {
                    row = new DownloadItem { Id = Guid.NewGuid() };
                    _items.Add(row.Id, row);
                    _browserItems.Add(file.Id, row);
                    InvalidateSortedFilterItems();
                    structure = true;
                }
                else if (row.BrowserFile == file) continue;
                var previous = row.BrowserFile;
                JobStatus previousStatus = row.Status;
                string previousName = row.Name;
                long previousSize = row.SizeBytes;
                DateTime previousCreated = row.CreatedUtc;
                row.UpdateFromBrowser(activity.Profile, file);
                bool sortKeyChanged = SortKeyChanged(row, previousStatus, previousName, previousSize, previousCreated);
                if (sortKeyChanged || previousStatus != row.Status) InvalidateSortedFilterItems();
                structure |= previous is null || previous.Name != file.Name || previous.Paused != file.Paused
                    || previous.CanResume != file.CanResume || sortKeyChanged;
                changed.Add(row.Id);
            }
            if (structure) RefreshList();
            else if (!_presentationSuspended && Visible && changed.Count > 0) _grid.RefreshRows(changed, static id => id);
            applied.TrySetResult(Visible && WindowState != FormWindowState.Minimized);
        });
        try { return await applied.Task.WaitAsync(TimeSpan.FromSeconds(3), ct); }
        catch (TimeoutException) { return false; }
    }

    internal void ClearBrowserActivity(string profile) => PostToUi(() =>
    {
        if (RemoveBrowserRows(item => item.BrowserProfile == profile)) RefreshList();
    });

    internal void FinishBrowserActivity(string id) => PostToUi(() =>
    {
        if (_recentBrowserCompletions.Count >= 256) _recentBrowserCompletions.Remove(_recentBrowserCompletions.First());
        _recentBrowserCompletions.Add(id);
        if (RemoveBrowserRows(item => item.BrowserFile!.Id == id)) RefreshList();
    });

    private bool RemoveBrowserRows(Func<DownloadItem, bool> predicate)
    {
        var removed = _browserItems.Values.Where(predicate).ToArray();
        foreach (var row in removed)
        {
            _browserItems.Remove(row.BrowserFile!.Id);
            _items.Remove(row.Id);
        }
        if (removed.Length > 0)
        {
            InvalidateSortedFilterItems();
            _grid.PruneChecks(_items.Keys);
        }
        return removed.Length > 0;
    }

    private void ControlBrowserDownload(DownloadItem row, string action)
    {
        if (row.BrowserFile is not { } file || row.BrowserProfile is not { } profile) return;
        if (action == "cancel" && file.Received > 0 &&
            VesperMessageBox.Show(this, "Cancel this Chrome download? Its downloaded data may be lost.",
                "Cancel download", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        _browserHandler?.SendBrowserCommand(profile, file.Id, action);
    }

    private void Enqueue(JobSnapshot snapshot) => EnqueueUpdate(snapshot.Id, snapshot);

    private void EnqueueUpdate(Guid id, JobSnapshot? snapshot)
    {
        bool post;
        lock (_inboxLock)
        {
            if (snapshot is not null && IsUnfinishedQueueWork(snapshot)) _unfinishedWorkArrived = true;
            if (snapshot is null || !_inbox.TryGetValue(id, out JobSnapshot? pending) || pending is not null)
                _inbox[id] = snapshot;
            post = !_inboxQueued;
            _inboxQueued = true;
        }
        if (post) PostToUi(DrainInbox);
    }

    private void DrainInbox()
    {
        KeyValuePair<Guid, JobSnapshot?>[] batch;
        bool unfinishedWorkArrived;
        lock (_inboxLock)
        {
            batch = [.. _inbox];
            _inbox.Clear();
            _inboxQueued = false;
            unfinishedWorkArrived = _unfinishedWorkArrived;
            _unfinishedWorkArrived = false;
        }

        bool cancelledCompletionPrompt = _completionPrompt is not null && unfinishedWorkArrived;
        if (cancelledCompletionPrompt) CancelQueueCompletionPrompt();

        string searchTerm = _presentationSuspended ? "" : _search.Text.Trim();
        bool sortBySize = _sort.SelectedText == "Size";
        bool structural = false;
        bool removedRows = false;
        List<JobSnapshot>? queueTerminations = null;
        foreach (var (id, snapshot) in batch)
        {
            if (snapshot is null || snapshot.IsUnacceptedBrowserCapture)
            {
                if (_items.Remove(id))
                {
                    InvalidateSortedFilterItems();
                    removedRows = true;
                }
                continue;
            }
            if (_items.TryGetValue(snapshot.Id, out DownloadItem? item))
            {
                JobStatus before = item.Status;
                JobState? previousState = item.Snapshot?.State;
                string name = item.Name;
                long size = item.SizeBytes;
                DateTime created = item.CreatedUtc;
                bool matched = searchTerm.Length > 0 && item.MatchesSearch(searchTerm);
                item.UpdateFrom(snapshot);
                bool sortKeyChanged = SortKeyChanged(item, before, name, size, created);
                if (before != item.Status || sortKeyChanged) InvalidateSortedFilterItems();
                if (IsQueueTermination(snapshot) && previousState != snapshot.State)
                    (queueTerminations ??= []).Add(snapshot);
                structural |= sortKeyChanged || NeedsListRefresh(item, before, name, size, matched, searchTerm, sortBySize);
                Announce(before, item);
            }
            else
            {
                var added = DownloadItem.From(snapshot);
                _items[snapshot.Id] = added;
                InvalidateSortedFilterItems();
                if (snapshot.Kind != JobKind.BrowserFile && snapshot.State != JobState.Cancelled)
                    ShowOnTaskbar();
                if (added.Status == JobStatus.Completed) Announce(JobStatus.Queued, added);
                if (IsQueueTermination(snapshot))
                    (queueTerminations ??= []).Add(snapshot);
                structural = true;
            }
        }
        if (removedRows) _grid.PruneChecks(_items.Keys);
        if (structural || removedRows) RefreshList();
        else if (!_presentationSuspended) { _grid.RefreshRows(batch, static row => row.Key); UpdateFooter(); }
        if (!cancelledCompletionPrompt && queueTerminations is not null) HandleQueueFinished(queueTerminations);
    }

    private static bool IsUnfinishedQueueWork(JobSnapshot snapshot) =>
        snapshot.Kind != JobKind.BrowserFile && !snapshot.IsUnacceptedBrowserCapture
        && snapshot.State is not (JobState.Completed or JobState.Cancelled);

    internal static bool HasUnfinishedQueueWork(IEnumerable<JobSnapshot> snapshots) =>
        snapshots.Any(IsUnfinishedQueueWork);

    private static bool IsQueueTermination(JobSnapshot snapshot) =>
        snapshot.Kind != JobKind.BrowserFile && !snapshot.IsUnacceptedBrowserCapture
        && snapshot.State is (JobState.Completed or JobState.Cancelled);

    internal static bool QueueFinishedAfterTransitions(IEnumerable<JobSnapshot> transitions,
        IEnumerable<JobSnapshot> currentSnapshots) =>
        transitions.Any(IsQueueTermination) && !HasUnfinishedQueueWork(currentSnapshots);

    private bool HasUnprocessedUnfinishedWork()
    {
        lock (_inboxLock) return _unfinishedWorkArrived;
    }

    private void HandleQueueFinished(IReadOnlyList<JobSnapshot> queueTerminations)
    {
        if (_engine is null || (!_prefs.OpenFolderWhenQueueFinishes && !HasQueuePowerActionPreference())) return;
        JobSnapshot[] currentSnapshots = _engine.Snapshots().ToArray();
        if (!QueueFinishedAfterTransitions(queueTerminations, currentSnapshots) || HasUnprocessedUnfinishedWork() || HasUnfinishedTorrents()) return;

        if (_prefs.OpenFolderWhenQueueFinishes && LatestCompletedQueueJob(currentSnapshots) is { } latest)
            _actions?.ShowFolder(latest);
        if (HasQueuePowerActionPreference()) StartQueueCompletionPrompt();
    }

    internal static JobSnapshot? LatestCompletedQueueJob(IEnumerable<JobSnapshot> snapshots) =>
        snapshots
            .Where(snapshot => snapshot.State == JobState.Completed && !snapshot.IsUnacceptedBrowserCapture
                && snapshot.Kind != JobKind.BrowserFile)
            .OrderByDescending(snapshot => snapshot.CompletedUtc ?? DateTime.MinValue)
            .FirstOrDefault();

    private bool HasQueuePowerActionPreference() =>
        _prefs.SleepWhenQueueFinishes || _prefs.ShutdownWhenQueueFinishes;

    private bool IsQueuePowerActionEnabled(QueuePowerAction action) => action switch
    {
        QueuePowerAction.Sleep => _prefs.SleepWhenQueueFinishes,
        QueuePowerAction.Shutdown => _prefs.ShutdownWhenQueueFinishes,
        _ => false
    };

    private void StartQueueCompletionPrompt()
    {
        if (_completionPrompt is not null || _engine is null || _exiting || IsDisposed
            || !HasQueuePowerActionPreference() || HasUnfinishedQueueWork(_engine.Snapshots())
            || HasUnprocessedUnfinishedWork() || HasUnfinishedTorrents())
            return;

        var prompt = new QueueCompletionPrompt(_colors, 60, _prefs.SleepWhenQueueFinishes,
            _prefs.ShutdownWhenQueueFinishes, OnQueueCompletionPromptClosed);
        _completionPrompt = prompt;
        try { prompt.Show(); }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            _completionPrompt = null;
            prompt.Dispose();
            System.Diagnostics.Trace.WriteLine(ex.Message, "Queue completion action");
        }
    }

    private void CancelQueueCompletionPrompt()
    {
        QueueCompletionPrompt? prompt = _completionPrompt;
        _completionPrompt = null;
        prompt?.Cancel();
    }

    private void OnQueueCompletionPromptClosed(QueueCompletionPrompt prompt, QueuePowerAction action)
    {
        if (!ReferenceEquals(_completionPrompt, prompt)) return;
        _completionPrompt = null;
        if (action == QueuePowerAction.None || _engine is null) return;

        QueueActionResult result;
        try
        {
            result = RequestQueuePowerAction(action,
                actionEnabled: () => IsQueuePowerActionEnabled(action),
                isShuttingDown: () => _exiting || IsDisposed,
                hasUnfinishedWork: () => _engine is null
                    || HasUnfinishedQueueWork(_engine.Snapshots()) || HasUnprocessedUnfinishedWork() || HasUnfinishedTorrents(),
                releaseSleepLock: () => EngineHost.HoldAwake(false),
                requestSleep: _requestSleep,
                requestShutdown: _requestShutdown);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine(ex.Message, "Queue completion action");
            result = QueueActionResult.Failed;
        }

        if (result == QueueActionResult.Failed)
        {
            string actionName = action == QueuePowerAction.Sleep ? "sleep" : "shut down";
            string detail = action == QueuePowerAction.Sleep
                ? "Windows refused or could not start sleep. Check the PC's power settings."
                : "Windows refused or could not start shutdown. Check shutdown permissions and apps that may block shutdown.";
            PresentNotice($"Could not {actionName} the PC", detail, VesperIcon.Warning, ShowFromTray);
        }
    }

    internal static QueueActionResult RequestQueuePowerAction(QueuePowerAction action,
        Func<bool> actionEnabled, Func<bool> isShuttingDown, Func<bool> hasUnfinishedWork,
        Action releaseSleepLock, Func<bool> requestSleep, Func<bool> requestShutdown)
    {
        if (action == QueuePowerAction.None || !actionEnabled() || isShuttingDown() || hasUnfinishedWork())
            return QueueActionResult.Skipped;
        releaseSleepLock();
        if (!actionEnabled() || isShuttingDown() || hasUnfinishedWork()) return QueueActionResult.Skipped;

        bool requested = action switch
        {
            QueuePowerAction.Sleep => requestSleep(),
            QueuePowerAction.Shutdown => requestShutdown(),
            _ => false
        };
        return requested ? QueueActionResult.Requested : QueueActionResult.Failed;
    }

    internal static bool NeedsListRefresh(DownloadItem item, JobStatus previousStatus, string previousName,
        long previousSize, bool previouslyMatched, string searchTerm, bool sortBySize)
    {
        if (previousStatus != item.Status || previousName != item.Name) return true;
        if (sortBySize && previousSize != item.SizeBytes) return true;
        return searchTerm.Length > 0 && previouslyMatched != item.MatchesSearch(searchTerm);
    }

    private bool SortKeyChanged(DownloadItem item, JobStatus previousStatus, string previousName,
        long previousSize, DateTime previousCreated)
    {
        return _sort.SelectedText switch
        {
            "Name" => previousName != item.Name,
            "Size" => previousSize != item.SizeBytes,
            "Status" => previousStatus != item.Status || previousName != item.Name,
            _ => previousCreated != item.CreatedUtc
        };
    }

    private void InvalidateSortedFilterItems() => _sortedFilterItems = null;

    /// <summary>Tray notifications only for real transitions the user would want to know about.</summary>
    private void Announce(JobStatus before, DownloadItem item)
    {
        if (before != item.Status) AnnounceToScreenReader(before, item);
        if (before == item.Status || item.Snapshot?.Kind == JobKind.BrowserFile) return;
        if (item.Status == JobStatus.Completed && before != JobStatus.Missing)
        {
            if (_prefs.FlashTaskbarOnCompletion && Visible && !_exiting)
                VesperWindowChrome.FlashTaskbar(this);
            if (_prefs.NotifyOnFinish && _tray is not null)
            {
                if (_prefs.PlayCompletionSound && !_notices.Any(notice => notice.IsCompletion))
                    VesperSounds.PlayCompletion();
                PresentNotice("Download complete", item.Name, VesperIcon.Check, () => OpenDownloadNotice(item.Id), duration: 3000);
            }
            return;
        }
        if (!_prefs.NotifyOnFinish || _tray is null) return;
        bool wasActive = before is JobStatus.Downloading or JobStatus.Resolving or JobStatus.Processing or JobStatus.Verifying or JobStatus.Converting
            or JobStatus.Waiting or JobStatus.WaitingRetry;
        if (!wasActive) return;
        switch (item.Status)
        {
            case JobStatus.NeedsLink:
                PresentNotice("Needs a new link", item.Name, VesperIcon.Clock, () => OpenDownloadNotice(item.Id));
                break;
            case JobStatus.NeedsAttention: case JobStatus.Failed: case JobStatus.Suspect:
                PresentNotice("Download needs attention", item.Name, VesperIcon.Warning, () => OpenDownloadNotice(item.Id));
                break;
        }
    }

    private Rectangle NoticeArea => _noticeWorkArea.IsEmpty ? Screen.FromPoint(Cursor.Position).WorkingArea : _noticeWorkArea;

    // Re-resolve expired media links; the engine checks whether the saved data can continue.
    private void QueueAutomaticRefresh(DownloadEngine engine, JobSnapshot job)
    {
        lock (_refreshGate)
        {
            if (_refreshClosing || !MediaSourceRescue.ShouldTryAutomatically(job)) return;
            Task refresh = Task.Run(() => AutoRefreshAsync(engine, job, _refreshStop.Token));
            _refreshTasks.Add(refresh);
            _ = refresh.ContinueWith(task => { lock (_refreshGate) _refreshTasks.Remove(task); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static async Task AutoRefreshAsync(DownloadEngine engine, JobSnapshot job, CancellationToken stop)
    {
        try
        {
            // A retained prefix may require a full byte-for-byte recheck. Give larger partials
            // a bounded longer budget; the recovery coordinator limits concurrent network work.
            double seconds = Math.Clamp(60 + job.CommittedBytes / (4d * 1024 * 1024), 60, 600);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
            RescueResult result = await MediaSourceRescue.RefreshAutomaticallyAsync(engine, job,
                EngineHost.MediaNetwork(options: engine.Options), timeout.Token);
            if (!result.Accepted) System.Diagnostics.Trace.WriteLine(result.Message, "Automatic link refresh");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine(ex.Message, "Automatic link refresh");
        }
    }

    // Narrator and other screen readers hear outcomes (finished, failed, needs attention) without the
    // user having to tab into the list. Throttled: one announcement per second, most recent wins.
    private DateTime _lastAnnouncement;
    private string? _pendingAnnouncement;
    private void AnnounceToScreenReader(JobStatus before, DownloadItem item)
    {
        if (!IsHandleCreated) return;
        string? text = item.Status switch
        {
            JobStatus.Completed when before != JobStatus.Missing => $"{item.Name} finished",
            JobStatus.Failed => $"{item.Name} failed",
            JobStatus.NeedsAttention or JobStatus.Suspect => $"{item.Name} needs attention",
            JobStatus.NeedsLink => $"{item.Name} needs a new link",
            _ => null
        };
        if (text is null) return;
        DateTime now = DateTime.UtcNow;
        TimeSpan elapsed = now - _lastAnnouncement;
        if (_lastAnnouncement != DateTime.MinValue && elapsed < TimeSpan.FromSeconds(1))
        {
            _pendingAnnouncement = text;
            _announcementTimer.Stop();
            _announcementTimer.Interval = Math.Max(1, (int)Math.Ceiling(1_000 - elapsed.TotalMilliseconds));
            _announcementTimer.Start();
            return;
        }

        _announcementTimer.Stop();
        _pendingAnnouncement = null;
        RaiseScreenReaderAnnouncement(text);
    }

    private void FlushScreenReaderAnnouncement()
    {
        _announcementTimer.Stop();
        if (_pendingAnnouncement is not { } text) return;
        _pendingAnnouncement = null;
        RaiseScreenReaderAnnouncement(text);
    }

    private void RaiseScreenReaderAnnouncement(string text)
    {
        _lastAnnouncement = DateTime.UtcNow;
        try
        {
            AccessibilityObject.RaiseAutomationNotification(System.Windows.Forms.Automation.AutomationNotificationKind.ActionCompleted,
                System.Windows.Forms.Automation.AutomationNotificationProcessing.MostRecent, text);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            // No UI Automation client is listening; nothing to do.
        }
    }

    private void OpenDownloadNotice(Guid id)
    {
        ShowFromTray();
        if (Enabled && _engine?.Snapshot(id) is { } snapshot) RevealDownload(snapshot);
    }

    private void PresentNotice(string title, string detail, VesperIcon symbol, Action activate, int duration = 5000)
    {
        if (_exiting || IsDisposed) return;
        var notice = new VesperNotice();
        notice.FormClosed += (_, _) =>
        {
            if (_notices.Remove(notice)) PositionNotices();
        };
        _notices.Insert(0, notice);
        PositionNotices();
        notice.Present(title, detail, symbol, _colors, activate, duration);
        PositionNotices(); // Showing on another monitor can change the window's DPI.
    }

    private void PositionNotices()
    {
        const int maxNotices = 4;
        Rectangle area = NoticeArea;
        int bottom = area.Bottom;
        for (int i = 0; i < _notices.Count; i++)
        {
            VesperNotice notice = _notices[i];
            if (i == maxNotices || !notice.PositionInStack(area, bottom, first: i == 0))
            {
                while (_notices.Count > i)
                {
                    VesperNotice oldest = _notices[^1];
                    _notices.RemoveAt(_notices.Count - 1);
                    oldest.Dispose();
                }
                break;
            }
            bottom = notice.Top;
        }
    }

    private void RememberNoticeMonitor()
    {
        if (Visible && WindowState != FormWindowState.Minimized) _noticeWorkArea = Screen.FromControl(this).WorkingArea;
    }

    // window, tray and lifecycle

    private void BuildTray()
    {
        var menu = new ContextMenuStrip();
        void Add(string text, VesperIcon icon, EventHandler action)
        {
            var item = new ToolStripMenuItem(text, null, action) { Tag = icon };
            menu.Items.Add(item);
        }
        Add("Open VESPER", VesperIcon.Quality, (_, _) => ShowFromTray());
        Add("Add download…", VesperIcon.Plus, (_, _) => { ShowFromTray(); AddDownload(); });
        Add("Open torrent…", VesperIcon.Download, (_, _) => { ShowFromTray(); OpenTorrentFile(); });
        menu.Items.Add(new ToolStripSeparator());
        Add("Pause all", VesperIcon.Pause, async (_, _) =>
        {
            _engine!.PauseAll();
            foreach (var item in _items.Values.Where(item => item.Torrent is not null && item.Status == JobStatus.Downloading).ToArray())
                await ControlTorrentAsync(item.Id, false);
        });
        Add("Resume all", VesperIcon.Play, async (_, _) =>
        {
            _engine!.ResumeAll();
            foreach (var item in _items.Values.Where(item => item.Torrent is not null && item.Status == JobStatus.Paused).ToArray())
                await ControlTorrentAsync(item.Id, true);
        });
        menu.Items.Add(new ToolStripSeparator());
        Add("Exit VESPER", VesperIcon.Close, (_, _) => ExitApplication());

        _tray = new NotifyIcon { Icon = Icon, Text = "VESPER " + Vesper.Shared.BuildInfo.Version(typeof(Form1).Assembly), Visible = true, ContextMenuStrip = menu };
        ApplyTrayAppearance();
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowFromTray(); };
    }

    private void ApplyTrayAppearance()
    {
        if (_tray?.ContextMenuStrip is not { } menu) return;
        VesperMenuTheme.ApplyFormatted(menu, _colors, itemWidth: 180, dpi: DeviceDpi, prepareItems: () =>
        {
            foreach (ToolStripMenuItem item in menu.Items.OfType<ToolStripMenuItem>())
                if (item.Tag is VesperIcon icon)
                    item.Image = VesperMenuTheme.IconImage(icon, _colors, DeviceDpi);
        });
    }

    internal bool CanRunStartupMaintenance => !IsDisposed && !Disposing && !_exiting && Enabled;

    internal void RequestShow() => PostToUi(ShowFromTray);

    private void ShowOnTaskbar()
    {
        if (Visible || _exiting || !Enabled) return;
        _allowVisible = true;
        VesperWindowChrome.ShowMinimized(this);
    }

    internal void ShowFromTray()
    {
        _allowVisible = true;
        // Restore presentation and synchronously paint the visible child tree
        // while DWM keeps the window cloaked, so tray restoration never exposes
        // an unpainted redirection surface before WM_PAINT finishes.
        _restoringPresentation = true;
        try
        {
            VesperWindowChrome.RevealPainted(this, () =>
            {
                SetPresentationSuspended(false);
                PrepareDecorativeSurfaces();
                Show();
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Activate();
            });
        }
        finally { _restoringPresentation = false; }
    }

    private bool HasActiveDownloads() => _hasActiveDownloads() || HasActiveTorrents();

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_exiting || e.CloseReason != CloseReason.UserClosing) CancelQueueCompletionPrompt();
        if (_engine is not null && !_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            if (_prefs.CloseToTray) Hide();
            else ExitApplication();
            return;
        }
        if (_torrents is not null && !_torrentClosing && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            _ = FinishTorrentShutdownAsync();
            return;
        }
        base.OnFormClosing(e);
    }

    /// <summary>Exits explicitly. Active downloads are never abandoned silently: the user decides.</summary>
    private void ExitApplication()
    {
        if (!ConfirmExitApplication(HasActiveDownloads())) return;
        BeginExitApplication();
    }

    private bool ConfirmExitApplication(bool activeDownloads) =>
        !activeDownloads || _confirmExitWithDownloads() == DialogResult.Yes;

    private DialogResult ConfirmExitWithDownloads() => VesperMessageBox.Show(this,
        "Downloads are still running.\n\nExit now? Running downloads will be paused safely and resume next time VESPER starts.",
        "Exit VESPER", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);

    private void BeginExitApplication()
    {
        if (_exiting || IsDisposed) return;
        _exiting = true;
        CancelQueueCompletionPrompt();
        _allowVisible = true;
        Close();
    }

    internal async Task<string?> HandleSetupExitRequestAsync(string json, CancellationToken ct)
    {
        if (!SetupExitProtocol.TryReadRequest(json, out string id)) return null;
        if (ct.IsCancellationRequested || IsDisposed || !IsHandleCreated)
            return SetupExitProtocol.CreateResponse(id, accepted: false);

        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            BeginInvoke(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    decision.TrySetResult(false);
                    return;
                }
                if (_exiting || IsDisposed)
                {
                    decision.TrySetResult(true);
                    return;
                }

                bool activeDownloads = HasActiveDownloads();
                if (activeDownloads) ShowFromTray();
                decision.TrySetResult(ConfirmExitApplication(activeDownloads));
            });
        }
        catch (InvalidOperationException)
        {
            return SetupExitProtocol.CreateResponse(id, accepted: false);
        }

        bool accepted;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try { accepted = await decision.Task.WaitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { accepted = false; }
        }
        return SetupExitProtocol.CreateResponse(id, accepted);
    }

    internal void SetupExitResponseWritten()
    {
        PostToUi(BeginExitApplication);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        CancelQueueCompletionPrompt();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Task[] refreshes;
        lock (_refreshGate)
        {
            _refreshClosing = true;
            refreshes = [.. _refreshTasks];
        }
        _refreshStop.Cancel();
        Task drained = Task.WhenAll([.. refreshes, _bridge?.StopAsync() ?? Task.CompletedTask]);
        Task release = drained.ContinueWith(task =>
        {
            _ = task.Exception;
            _browserHandler?.CloseResolver();
            _refreshStop.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try { release.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException ex) { System.Diagnostics.Trace.WriteLine(ex.Message, "VESPER shutdown"); }
        foreach (VesperNotice notice in _notices) notice.Dispose();
        _notices.Clear();
        VesperSounds.Stop();
        _tray?.ContextMenuStrip?.Dispose();
        _tray?.Dispose();
        EngineHost.HoldAwake(false);
        if (!_torrentClosing) _ = CloseTorrentsAsync();
        _engine?.Dispose();
        base.OnFormClosed(e);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) _engine?.WakeWaiting();   // connections made before sleep are dead
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.Accessibility or UserPreferenceCategory.Color
            or UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle)) return;
        PostToUi(() =>
        {
            if (UiKit.Palette(_prefs) != _colors) ApplyAppearance();
        });
    }

    private void OnActivatedWindow()
    {
        if (_engine is null) return;
        if (DateTime.UtcNow - _lastAvailabilityCheck > TimeSpan.FromSeconds(10))
        {
            _lastAvailabilityCheck = DateTime.UtcNow;
            _ = _engine.RefreshAvailabilityAsync();
        }
        if (_prefs.WatchClipboard) SuggestClipboardLink();
    }

    /// <summary>Opt-in: offers (never starts) a download when a plausible file link was copied.</summary>
    private void SuggestClipboardLink()
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            string text = Clipboard.GetText().Trim();
            if (text == _lastClipboard || text.Contains('\n') || !UrlPolicy.TryParse(text, out Uri uri, out _)) return;
            _lastClipboard = text;
            string ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (ext is not (".zip" or ".rar" or ".7z" or ".iso" or ".exe" or ".msi" or ".mp4" or ".mkv" or ".webm" or ".mp3" or ".flac" or ".pdf" or ".m3u8" or ".epub")) return;
            if (_tray is not null)
                PresentNotice("Link copied", "Add " + FileNames.FromUrl(uri) + " to VESPER", VesperIcon.Clipboard,
                    () => { ShowFromTray(); AddDownload(text); });
        }
        catch (System.Runtime.InteropServices.ExternalException) { /* another program holds the clipboard; try again next time */ }
    }

    // drag and drop

    protected override void OnDragEnter(DragEventArgs drgevent)
    {
        drgevent.Effect = drgevent.Data?.GetDataPresent(DataFormats.Text) == true
            || drgevent.Data?.GetDataPresent(DataFormats.UnicodeText) == true
            || UrlShortcutPaths(drgevent.Data).Length > 0 || TorrentPaths(drgevent.Data).Length > 0
            ? DragDropEffects.Copy : DragDropEffects.None;
        base.OnDragEnter(drgevent);
    }

    protected override void OnDragDrop(DragEventArgs drgevent)
    {
        base.OnDragDrop(drgevent);
        string[] torrents = TorrentPaths(drgevent.Data);
        if (torrents.Length > 0)
        {
            BeginInvoke((Action)(async () =>
            {
                foreach (string path in torrents) await AddTorrentAsync(path, _prefs.DefaultFolder, true);
            }));
            return;
        }
        string[] shortcuts = UrlShortcutPaths(drgevent.Data);
        if (shortcuts.Length > 0)
        {
            BeginInvoke((Action)(() => _ = AddUrlShortcutsAsync(shortcuts)));
            return;
        }
        string? text = drgevent.Data?.GetData(DataFormats.UnicodeText) as string ?? drgevent.Data?.GetData(DataFormats.Text) as string;
        if (!string.IsNullOrWhiteSpace(text)) BeginInvoke(() => AddDownload(text));
    }

    private async Task AddUrlShortcutsAsync(string[] paths)
    {
        try
        {
            string[] urls = await Task.Run(() => paths.Select(ReadInternetShortcut).OfType<string>().ToArray());
            if (IsDisposed) return;
            if (urls.Length > 0)
                AddDownload(string.Join(Environment.NewLine, urls));
            else
                VesperMessageBox.Show(this, "The dropped .url file did not contain a valid web link.",
                    "Can't add link", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            if (!IsDisposed)
                VesperMessageBox.Show(this, "The dropped .url file couldn't be read.",
                    "Can't add link", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private static string[] UrlShortcutPaths(IDataObject? data)
    {
        if (data?.GetDataPresent(DataFormats.FileDrop) != true) return [];
        try
        {
            return data.GetData(DataFormats.FileDrop) is string[] files
                ? files.Where(file => !string.IsNullOrWhiteSpace(file)
                    && Path.GetExtension(file).Equals(".url", StringComparison.OrdinalIgnoreCase)).Take(50).ToArray()
                : [];
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or ArgumentException or InvalidCastException)
        {
            return [];
        }
    }

    internal static string? ReadInternetShortcut(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (!Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase)) return null;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 0 or > 32 * 1024) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            for (int lineNumber = 0; lineNumber < 64 && reader.ReadLine() is { } line; lineNumber++)
            {
                if (!line.StartsWith("URL=", StringComparison.OrdinalIgnoreCase)) continue;
                string candidate = line[4..].Trim();
                return Vesper.Engine.UrlPolicy.TryParse(candidate, out Uri url, out _) ? url.AbsoluteUri : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
        }
        return null;
    }

    // layout (unchanged structure)

    private void WireEvents()
    {
        AllowDrop = true;
        _filter.SetItems("Everything", "Downloading", "Paused", "Queued", "Completed", "Needs attention");
        _sort.SetItems("Newest first", "Name", "Size", "Status");

        _grid.CheckStateChanged += UpdateSelectedTools;
        _grid.DetailsRequested += item =>
        {
            if (item.Torrent is not null) ToggleTorrentExpansion(item);
            else ShowDetails(item);
        };
        _grid.OpenRequested += item =>
        {
            if (item.Torrent is not null) ToggleTorrentExpansion(item);
            else if (item.TorrentParentId is not null) OpenTorrentFolder(item);
            else if (item.Snapshot is { State: JobState.Completed, FileMissing: false } s) _actions?.Open(s);
        };
        _grid.MenuRequested += (record, position) =>
        {
            _menuTarget = record;
#if DEBUG
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            _rowMenu.Show(position);
#if DEBUG
            System.Diagnostics.Debug.WriteLine($"VESPER row menu Show(): {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
#endif
        };
        _rowMenu.SuspendLayout();
        try { BuildMenuOnce(); }
        finally { _rowMenu.ResumeLayout(false); }
        _rowMenu.Opening += ConfigureRowMenu;
        // Create the native menu handles right after the window exists, without a timer, so the first right-click is instant.
        HandleCreated += (_, _) => BeginInvoke((Action)(() =>
        {
            if (!IsDisposed) { _ = _rowMenu.Handle; _ = _bandwidthMenu.DropDown.Handle; _ = _priorityMenu.DropDown.Handle; }
        }));
        _tooltips.SetToolTip(_settings, "Settings");
        _tooltips.SetToolTip(_add, "Add download (Ctrl+N)");
        _tooltips.SetToolTip(_searchFrame, "Search downloads");
        _add.Click += (_, _) => AddDownload();
        _settings.Click += (_, _) => OpenSettings();
        // Typing refilters once the keystrokes pause, not on every character (VES-019).
        _searchDebounce.Tick += (_, _) => { _searchDebounce.Stop(); RefreshList(); };
        _search.TextChanged += (_, _) => { _searchDebounce.Stop(); _searchDebounce.Start(); };
        _filter.SelectedIndexChanged += (_, _) => RefreshList();
        _sort.SelectedIndexChanged += (_, _) => RefreshList();
        _pause.Click += (_, _) =>
        {
            foreach (var row in _grid.CheckedItems)
                if (row.Torrent is not null) _ = ControlTorrentAsync(row.Id, false);
                else if (row.BrowserFile is { Paused: false }) ControlBrowserDownload(row, "pause");
                else if (row.Snapshot is { } s) _engine?.Pause(s.Id);
        };
        _resume.Click += (_, _) =>
        {
            foreach (var row in _grid.CheckedItems)
                if (row.Torrent is not null) _ = ControlTorrentAsync(row.Id, true);
                else if (row.BrowserFile is { Paused: true, CanResume: true }) ControlBrowserDownload(row, "resume");
                else if (row.Snapshot is { } s) _engine?.Resume(s.Id);
        };
        _remove.Click += async (_, _) => await RemoveOrCancelSelectedAsync();
        _clear.Click += (_, _) => _grid.ClearChecks();

        _mast.Decoration = PaintMast;
        _mast.Resize += (_, _) => LayoutMast();
        _normalTools.Resize += (_, _) => LayoutToolbar();
        _selectedTools.Resize += (_, _) => LayoutSelectionToolbar();
        _toolbar.Resize += (_, _) =>
        {
            LayoutToolbar();
            LayoutSelectionToolbar();
        };
        _searchFrame.Resize += (_, _) =>
        {
            _search.Width = Math.Max(40, _searchFrame.ClientSize.Width - UiKit.Scale(this, 50));
            _search.Top = Math.Max(2, (_searchFrame.Height - _search.Height) / 2);
        };
        _footer.Decoration = (graphics, _) =>
        {
            if (_botanicalArt is { } art)
                art.PaintLandscape(graphics, _footer.ClientRectangle, _colors.IsDark);
            else
            {
                using var pen = new Pen(_colors.Divider);
                graphics.DrawLine(pen, 0, 0, _footer.Width, 0);
            }
        };

        LayoutMast();
        LayoutToolbar();
        LayoutSelectionToolbar();
    }

    private List<JobSnapshot> CheckedSnapshots() =>
        [.. _grid.CheckedItems.Where(i => i.Snapshot is not null).Select(i => i.Snapshot!)];

    internal static bool CanCancel(JobSnapshot snapshot) =>
        snapshot.Kind != JobKind.BrowserFile && snapshot.State is not
            (JobState.Completed or JobState.Verifying or JobState.Finalizing or JobState.Converting);

    private async Task RemoveOrCancelSelectedAsync()
    {
        var torrents = _grid.CheckedItems.Where(row => row.Torrent is not null).ToArray();
        if (torrents.Length > 0 && torrents.Length == _grid.CheckedCount)
        {
            foreach (var row in torrents) await RemoveTorrentAsync(row.Id);
            return;
        }
        var browserRows = _grid.CheckedItems.Where(row => row.BrowserFile is not null).ToArray();
        if (browserRows.Length > 0 && browserRows.Length == _grid.CheckedCount)
        {
            foreach (var row in browserRows) ControlBrowserDownload(row, "cancel");
            return;
        }
        if (_actions is null) return;
        List<JobSnapshot> selected = CheckedSnapshots();
        if (selected.Count == 0) return;

        List<JobSnapshot> completed = selected.FindAll(s => s.State == JobState.Completed);
        if (completed.Count > 0)
        {
            _actions.Remove(completed);
        }
        else if (selected.Count == _grid.CheckedCount && selected.All(CanCancel))
        {
            await _actions.CancelAsync(selected);
        }
    }

    private void LayoutMast()
    {
        int edge = UiKit.Scale(this, 20);
        int y = Math.Max(0, (_mast.Height - _add.Height) / 2);
        _settings.SetBounds(_mast.ClientSize.Width - edge - _settings.Width, y, _settings.Width, _settings.Height);
        int gap = UiKit.Scale(this, 12);
        _add.Location = new Point(_settings.Left - gap - _add.Width, y);
        _brandIcon.SetBounds(edge, UiKit.Scale(this, 10), UiKit.Scale(this, 62), UiKit.Scale(this, 55));
        int brandX = _botanicalArt is null ? edge : _brandIcon.Right + UiKit.Scale(this, 9);
        _brandText.Location = new Point(brandX, UiKit.Scale(this, 12));
        _brandCaption.Location = new Point(brandX + UiKit.Scale(this, 1), UiKit.Scale(this, 49));
        Rectangle area = MastArtworkArea();
        if (area != _mastArtworkArea)
        {
            _mastArtworkArea = area;
            _mast.InvalidateDecoration();
        }
        else _mast.Invalidate(true);
    }

    private void LayoutToolbar()
    {
        int width = _normalTools.ClientSize.Width;
        int margin = UiKit.Scale(this, width < UiKit.Scale(this, 940) ? 14 : 24);
        int top = UiKit.Scale(this, 12);
        int height = UiKit.Scale(this, 32);
        int gap = UiKit.Scale(this, 12);
        int filterWidth = UiKit.Scale(this, 154);
        int sortWidth = UiKit.Scale(this, 149);
        int sortX = width - margin - sortWidth;
        _sort.SetBounds(sortX, top, sortWidth, height);
        int filterX = sortX - gap - filterWidth;
        _filter.SetBounds(filterX, top, filterWidth, height);
        int available = Math.Max(UiKit.Scale(this, 110), filterX - margin - UiKit.Scale(this, 18));
        int preferredMax = Math.Max(UiKit.Scale(this, 340), width / 2);
        _searchFrame.SetBounds(margin, top, Math.Min(available, preferredMax), height);
    }

    private void LayoutSelectionToolbar()
    {
        int top = UiKit.Scale(this, 12);
        int height = UiKit.Scale(this, 32);
        int gap = UiKit.Scale(this, 9);
        int x = UiKit.Scale(this, 24);
        _selectedLabel.Location = new Point(x, top + (height - _selectedLabel.Height) / 2);
        x += TextRenderer.MeasureText(_selectedLabel.Text, _selectedLabel.Font).Width + UiKit.Scale(this, 22);

        // Text and an icon need room; fixed 85px buttons truncated Resume and Remove.
        foreach (var button in new[] { _pause, _resume, _remove })
        {
            int width = Math.Max(UiKit.Scale(this, 100),
                TextRenderer.MeasureText(button.Text, button.Font).Width + UiKit.Scale(this, 53));
            button.SetBounds(x, top, width, height);
            x += width + gap;
        }
        int clearWidth = Math.Max(UiKit.Scale(this, 142),
            TextRenderer.MeasureText(_clear.Text, _clear.Font).Width + UiKit.Scale(this, 48));
        _clear.SetBounds(_selectedTools.Width - UiKit.Scale(this, 24) - clearWidth,
            top, clearWidth, height);
    }

    private Rectangle MastArtworkArea()
    {
        int left = Math.Max(_brandText.Right, _brandCaption.Right) + UiKit.Scale(this, 16);
        int right = _add.Left - UiKit.Scale(this, 20);
        int width = Math.Clamp(right - left, 0, UiKit.Scale(this, 280));
        int inset = UiKit.Scale(this, 3);
        return new Rectangle(right - width, inset, width, Math.Max(0, _mast.Height - 2 * inset));
    }

    private void PrepareDecorativeSurfaces()
    {
        if (_botanicalArt is null) return;
        _mast.PrepareDecoration();
        _footer.PrepareDecoration();
    }

    private void PaintMast(Graphics graphics, Rectangle clip)
    {
        if (_botanicalArt is { } art)
        {
            art.PaintHeader(graphics, _mast.ClientRectangle, clip, MastArtworkArea(), dialog: false);
            return;
        }
        using var border = new Pen(_colors.Divider);
        graphics.DrawLine(border, 0, _mast.Height - 1, _mast.Width, _mast.Height - 1);
    }

    // Background transfers keep their model, notifications, browser bridge
    // and safety logic. Only window presentation is suspended.
    internal void SetPresentationSuspended(bool suspended)
    {
        if (IsDisposed || Disposing || _exiting || _presentationSuspended == suspended) return;
        _presentationSuspended = suspended;
        if (suspended)
        {
            _searchDebounce.Stop();
            _historySearch?.Cancel();
            _historySearch = null;
            _diskForecastTimer.Stop();
            _availableDiskSpace.Clear();
            _lastDiskProbeUtc = DateTime.MinValue;
            InvalidateSortedFilterItems();
            _grid.SetPresentationSuspended(true);
            // Retain small static artwork and its opaque surfaces across tray
            // cycles. Gallery posters and other heavy resources still retire.
        }
        else
        {
            // A cold hidden launch still needs its first artwork acquisition.
            // An ordinary tray wake must not reapply the entire appearance.
            if (UiKit.Palette(_prefs) != _colors || (_colors.Botanical && _botanicalArt is null))
                ApplyAppearance();
            RefreshList();
            _grid.SetPresentationSuspended(false);
        }
    }

    private void ApplyAppearance()
    {
        _colors = UiKit.Palette(_prefs);
        VesperWindowChrome.ApplyNativeColors(_colors);
        foreach (VesperNotice notice in _notices) notice.ApplyPalette(_colors);
        if (_colors.Botanical)
        {
            if (!_presentationSuspended) _botanicalArt ??= BotanicalArt.Acquire(_colors);
        }
        else
        {
            _brandIcon.Image = null;
            _botanicalArt?.Dispose();
            _botanicalArt = null;
        }
        _brandIcon.Image = _botanicalArt?.Butterfly;
        _brandIcon.Visible = _brandIcon.Image is not null;
        _mast.CacheDecoration = _footer.CacheDecoration = _botanicalArt is not null;
        VesperWindowChrome.Apply(this, _colors);
        BackColor = _colors.Back;
        ForeColor = _colors.Text;
        _mast.BackColor = _colors.Surface;
        _toolbar.BackColor = _normalTools.BackColor = _colors.Botanical ? _colors.Surface : _colors.Back;
        _selectedTools.BackColor = _colors.HighContrast ? _colors.Surface : _colors.Selection;
        _footer.BackColor = _colors.Botanical ? _colors.Surface : _colors.Secondary;
        _footer.Height = UiKit.Scale(this, _colors.Botanical ? 48 : 30);
        _footerLabel.ForeColor = _colors.Muted;
        _brandText.ForeColor = _colors.Text;
        _brandCaption.ForeColor = _colors.Muted;
        _selectedLabel.ForeColor = _colors.Text;

        foreach (var button in new[] { _add, _settings, _pause, _resume, _remove, _clear })
            button.ApplyPalette(_colors);
        _searchFrame.FillColor = _colors.Surface;
        _searchFrame.OutlineColor = _colors.Border;
        _searchFrame.FocusColor = _colors.MutedGreen;
        _searchFrame.SearchIconColor = VesperDrawing.Ink(VesperIcon.Search, _colors);
        _search.BackColor = _colors.Surface;
        _search.ForeColor = _colors.Text;
        _filter.ApplyPalette(_colors);
        _sort.ApplyPalette(_colors);
        _grid.ApplyAppearance(_colors, _prefs.Density);
        RefreshMenuStyle();
        ApplyTrayAppearance();
        LayoutMast();
        _mast.InvalidateDecoration();
        _footer.InvalidateDecoration();
        if (!_presentationSuspended && Visible) PrepareDecorativeSurfaces();
        _searchFrame.Invalidate();
        UpdateFooter();
    }

    // list

    internal event Action? PreviewAddRequested;
    internal event Action? PreviewSettingsRequested;
    internal void RefreshPreviewAppearance() => ApplyAppearance();

    internal void LoadPreviewRows(IEnumerable<DownloadItem> rows)
    {
        if (_engine is not null) throw new InvalidOperationException("Sample data requires an offline window.");
        _items.Clear();
        foreach (var row in rows) _items.Add(row.Id, row);
        InvalidateSortedFilterItems();
        RefreshList();
    }

    private void RefreshList()
    {
        if (_presentationSuspended) return;
        _historySearch?.Cancel();
        _historySearch = null;
        string term = _search.Text.Trim();
        IReadOnlyList<DownloadItem> records = GetSortedFilterItems();
        bool emptyInbox = records.Count == 0 && term.Length == 0 && _filter.SelectedText == "Everything";
        _grid.EmptyTitle = emptyInbox ? "No downloads yet" : "No matching downloads";
        _grid.EmptyHint = emptyInbox ? "Add a link or send one from your browser." : "";
        if (term.Length == 0)
        {
            ShowRows(records);
            return;
        }

        var matches = new bool[records.Count];
        var sources = new List<(int Index, JobSnapshot Snapshot)>();
        for (int i = 0; i < records.Count; i++)
        {
            DownloadItem row = records[i];
            if (row.MatchesSearchFields(term)) matches[i] = true;
            else if (row.Snapshot is { SourceNeedsLoading: true } deferred) sources.Add((i, deferred));
            else if (row.Snapshot is { } snapshot) matches[i] = DownloadItem.MatchesSearchAddress(snapshot, term);
        }
        if (sources.Count == 0)
        {
            ShowRows(records.Where((_, i) => matches[i]).ToList());
        }
        else
        {
            var search = _historySearch = new CancellationTokenSource();
            _ = FindHistorySourcesAsync(term, records, matches, sources, search);
        }
    }

    private async Task FindHistorySourcesAsync(string term, IReadOnlyList<DownloadItem> records, bool[] matches,
        List<(int Index, JobSnapshot Snapshot)> sources, CancellationTokenSource search)
    {
        try
        {
            await Task.Run(() =>
            {
                foreach (var (index, snapshot) in sources)
                {
                    search.Token.ThrowIfCancellationRequested();
                    matches[index] = DownloadItem.MatchesSearchAddress(snapshot, term);
                }
            }, search.Token);
            if (!IsDisposed && !_presentationSuspended && !search.IsCancellationRequested && ReferenceEquals(_historySearch, search) && _search.Text.Trim() == term)
                ShowRows(records.Where((_, i) => matches[i]).ToList());
        }
        catch (OperationCanceledException) when (search.IsCancellationRequested) { }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            if (!IsDisposed && ReferenceEquals(_historySearch, search))
                VesperMessageBox.Show(this, ex.Message, "Search downloads", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (ReferenceEquals(_historySearch, search)) _historySearch = null;
            search.Dispose();
        }
    }

    private void ShowRows(IReadOnlyList<DownloadItem> rows)
    {
        _grid.SetItems(ExpandTorrentRows(rows));
        UpdateFooter();
        UpdateSelectedTools();
    }

    private IReadOnlyList<DownloadItem> GetSortedFilterItems()
    {
        string order = _sort.SelectedText;
        string filter = _filter.SelectedText;
        bool hideMissing = !_prefs.ShowMissingCompleted;
        if (_sortedFilterItems is not null && _sortedFilterOrder == order
            && _sortedFilterMode == filter && _sortedFilterHidesMissing == hideMissing)
            return _sortedFilterItems;

        IEnumerable<DownloadItem> records = _items.Values;
        if (hideMissing) records = records.Where(r => r.Status != JobStatus.Missing);
        records = filter switch
        {
            "Downloading" => records.Where(r => r.Status is JobStatus.Downloading or JobStatus.Resolving or JobStatus.Processing or JobStatus.Converting),
            "Paused" => records.Where(r => r.Status == JobStatus.Paused),
            "Queued" => records.Where(r => r.Status is JobStatus.Queued or JobStatus.Waiting or JobStatus.WaitingRetry),
            "Completed" => records.Where(r => r.Status is JobStatus.Completed or JobStatus.Missing),
            "Needs attention" => records.Where(r => r.Status is JobStatus.NeedsLink or JobStatus.Missing or JobStatus.Suspect
                or JobStatus.NeedsAttention or JobStatus.Failed),
            _ => records
        };
        records = order switch
        {
            "Name" => records.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            "Size" => records.OrderByDescending(r => r.SizeBytes),
            "Status" => records.OrderBy(r => r.Status).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase),
            _ => records.OrderByDescending(r => r.CreatedUtc)
        };
        _sortedFilterItems = records.ToList();
        _sortedFilterOrder = order;
        _sortedFilterMode = filter;
        _sortedFilterHidesMissing = hideMissing;
        return _sortedFilterItems;
    }

    private void UpdateFooter()
    {
        if (_presentationSuspended) return;
        int active = 0, queued = 0, attention = 0, missing = 0;
        double speed = 0;
        List<JobSnapshot>? pending = null;
        foreach (DownloadItem item in _items.Values)
        {
            switch (item.Status)
            {
                case JobStatus.Downloading or JobStatus.Resolving: active++; break;
                case JobStatus.Queued or JobStatus.Waiting or JobStatus.WaitingRetry: queued++; break;
                case JobStatus.NeedsLink or JobStatus.NeedsAttention or JobStatus.Failed or JobStatus.Suspect: attention++; break;
                case JobStatus.Missing: missing++; break;
            }
            if (item.Snapshot is not { } snapshot) continue;
            if (snapshot.State == JobState.Downloading) speed += snapshot.SpeedBytesPerSecond;
            if (QueueDiskForecast.IsPending(snapshot)) (pending ??= []).Add(snapshot);
        }

        var parts = new List<string>();
        if (active > 0) parts.Add($"{active} downloading");
        if (queued > 0) parts.Add($"{queued} queued");
        if (attention > 0) parts.Add($"{attention} need attention");
        if (parts.Count == 0)
        {
            int count = _items.Count - (_prefs.ShowMissingCompleted ? 0 : missing);
            if (count > 0) parts.Add($"{count} download{(count == 1 ? "" : "s")}");
        }
        if (speed > 0) parts.Add("↓ " + Formatting.Rate(speed));

        if (_engine is not null && pending is not null)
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

        DiskForecastVolume[] lowSpace = pending is null || _availableDiskSpace.Count == 0 ? []
            : QueueDiskForecast.Calculate(pending, _availableDiskSpace,
                _engine?.Options.FreeSpaceReserve ?? 0).Where(volume => volume.IsShort).ToArray();
        if (lowSpace.Length > 0) parts.Add(QueueDiskForecast.Summary(lowSpace));
        string details = QueueDiskForecast.Details(lowSpace);
        if (_footerLabel.AccessibleDescription != details)
        {
            _footerLabel.AccessibleDescription = details;
            _tooltips.SetToolTip(_footerLabel, details);
        }
        _footerLabel.ForeColor = lowSpace.Length > 0 ? _colors.ProgressRed : _colors.Muted;

        string text = string.Join("    |    ", parts);
        if (_footerLabel.Text != text) _footerLabel.Text = text;
    }

    private async Task RefreshDiskSpaceAsync(IReadOnlyList<JobSnapshot>? pending = null)
    {
        if (_engine is null || _diskProbeRunning || IsDisposed || _presentationSuspended) return;
        pending ??= _items.Values.Select(item => item.Snapshot).OfType<JobSnapshot>()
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
            if (!IsDisposed && !_presentationSuspended) _availableDiskSpace = new Dictionary<string, long?>(free, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or System.Security.SecurityException)
        {
            if (!IsDisposed && !_presentationSuspended)
                _availableDiskSpace = roots.ToDictionary(root => root, _ => (long?)null, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _diskProbeRunning = false;
            _lastDiskProbeUtc = _presentationSuspended ? DateTime.MinValue : DateTime.UtcNow;
        }

        if (!IsDisposed) UpdateFooter();
    }

    private void UpdateSelectedTools()
    {
        if (_presentationSuspended) return;
        int count = _grid.CheckedCount;
        bool showSelected = count > 0;
        if (_selectedTools.Visible != showSelected) _selectedTools.Visible = showSelected;
        if (_normalTools.Visible == showSelected) _normalTools.Visible = !showSelected;
        Control activeTools = showSelected ? _selectedTools : _normalTools;
        if (_toolbar.Controls.GetChildIndex(activeTools) != 0) activeTools.BringToFront();

        _selectedLabel.Text = $"{count} selected";
        var selected = _grid.CheckedItems;
        _pause.Enabled = selected.Any(r => r.BrowserFile is { Paused: false }
            || r.BrowserFile is null && (r.Status is JobStatus.Downloading or JobStatus.Queued or JobStatus.Resolving or JobStatus.WaitingRetry or JobStatus.Waiting));
        _resume.Enabled = selected.Any(r => r.BrowserFile is { Paused: true, CanResume: true }
            || r.Torrent is not null && r.Status is JobStatus.Paused or JobStatus.Failed or JobStatus.NeedsAttention
            || r.Snapshot is { IsCleanupPending: false, State: JobState.Paused or JobState.Failed or JobState.NeedsAttention });
        JobSnapshot[] native = [.. selected.Where(r => r.Snapshot is not null).Select(r => r.Snapshot!)];
        bool allNative = native.Length == count && count > 0;
        bool allBrowser = count > 0 && selected.All(r => r.BrowserFile is not null);
        bool onlyUnfinished = allBrowser || allNative && native.All(CanCancel);
        _remove.Text = onlyUnfinished ? "Cancel" : "Remove";
        _remove.Symbol = onlyUnfinished ? VesperIcon.Close : VesperIcon.RemoveList;
        _remove.Enabled = onlyUnfinished || native.Any(s => s.State == JobState.Completed)
            || count > 0 && selected.All(r => r.Torrent is not null);
        if (showSelected) LayoutSelectionToolbar();
    }

    // commands

    private void ShowDetails(DownloadItem record)
    {
        if (record.Torrent is not null || record.TorrentParentId is not null)
        { _ = EditTorrentAsync(record.TorrentParentId ?? record.Id); return; }
        if (_engine is null || _actions is null || record.Snapshot is null) return;
        JobSnapshot current = _engine.Snapshot(record.Id) ?? record.Snapshot;
        using var dialog = new DownloadDetailsForm(_engine, _actions, current, _prefs);
        dialog.ShowDialog(this);
    }

    private async void AddDownload(string? initialText = null)
    {
        if (_engine is null) { PreviewAddRequested?.Invoke(); return; }
        if (initialText is not null && (TorrentTransfers.IsMagnet(initialText) || TorrentTransfers.IsTorrentUrl(initialText)))
        {
            _ = AddTorrentAsync(initialText, _prefs.DefaultFolder, true);
            return;
        }
        using var dialog = new AddDownloadForm(_prefs, initialText);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (dialog.TorrentFiles.Count > 0)
        {
            foreach (string path in dialog.TorrentFiles) await AddTorrentAsync(path, _prefs.DefaultFolder, true);
            return;
        }

        // The dialog only passes a folder when it differs from the default, so category subfolders still apply.
        string? folder = string.Equals(dialog.Destination, _prefs.DefaultFolder, StringComparison.OrdinalIgnoreCase) ? null : dialog.Destination;
        var problems = new List<string>();
        Guid? duplicateToShow = null;
        void Record(AddResult result, string url)
        {
            if (result.Status == AddStatus.Duplicate)
                duplicateToShow ??= result.JobId;
            else if (!result.Ok)
                problems.Add($"{UrlPolicy.Redact(url)}\n   {result.Message}");
        }

        foreach (MediaDownloadChoice media in dialog.MediaJobs)
        {
            AddResult result = _engine.Add(new AddRequest(media.Url, folder, media.FileName,
                StartNow: !dialog.QueueOnly, Referer: media.Referer, UserAgent: media.UserAgent,
                Kind: media.Kind, OriginalPageUrl: media.OriginalPageUrl,
                MediaProvider: media.Provider, MediaId: media.MediaId,
                MediaQuality: media.Quality, MediaThumbnailUrl: media.ThumbnailUrl,
                MediaExpiresAt: media.ExpiresAt, MediaPlanJson: media.MediaPlanJson, MediaFormatId: media.FormatId,
                Output: media.Output, MediaMetadataJson: media.MediaMetadataJson, Secrets: media.Secrets,
                HostCookies: media.HostCookies, OriginHeader: media.OriginHeader));
            Record(result, media.Url);
        }
        foreach (string url in dialog.DownloadUrls)
        {
            if (TorrentTransfers.IsMagnet(url) || TorrentTransfers.IsTorrentUrl(url))
            {
                await AddTorrentAsync(url, dialog.Destination ?? _prefs.DefaultFolder, !dialog.QueueOnly);
                continue;
            }
            bool hls = Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
            AddResult result = _engine.Add(new AddRequest(url, folder, StartNow: !dialog.QueueOnly, Kind: hls ? JobKind.Hls : JobKind.Http));
            Record(result, url);
        }
        if (duplicateToShow is Guid duplicateId && _engine.Snapshot(duplicateId) is { } existing)
        {
            string nextStep = existing.State switch
            {
                JobState.Failed => "Use Resume or Start over from its row.",
                JobState.NeedsLink => "Use Replace link from its row.",
                JobState.NeedsAttention => "Open Details from its row to see the recovery actions.",
                JobState.Suspect => "Open Details to inspect the partial file or start over.",
                _ => "Review or manage it from its row."
            };
            DialogResult show = VesperMessageBox.Show(this,
                $"{existing.FileName} is already in your list. {nextStep}\n\nShow the existing row now?",
                "Download already exists", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (show == DialogResult.Yes) RevealDownload(existing);
        }
        if (problems.Count > 0)
            VesperMessageBox.Show(this, "Some links were not added:\n\n" + string.Join("\n\n", problems), "Add download", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void ImportDownloadList(IWin32Window owner)
    {
        if (_engine is null) return;
        using var picker = new OpenFileDialog
        {
            Title = "Import download list",
            Filter = "VESPER lists (*.json;*.csv)|*.json;*.csv",
            CheckFileExists = true,
            Multiselect = false
        };
        if (picker.ShowDialog(owner) != DialogResult.OK) return;
        if (!TryReadDownloadListFile(picker.FileName, out string contents, out string readError))
        {
            VesperMessageBox.Show(owner, readError, "Import download list", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        DownloadListReadResult parsed = DownloadListTransfer.Read(contents, Path.GetExtension(picker.FileName));
        if (!parsed.Success)
        {
            VesperMessageBox.Show(owner, parsed.Error ?? "The list could not be imported.", "Import download list",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (parsed.Entries.Count == 0)
        {
            VesperMessageBox.Show(owner, "The list contains no downloads.", "Import download list",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        int queued = parsed.Entries.Count(entry => entry.State == DownloadListState.Queued);
        int paused = parsed.Entries.Count - queued;
        string prompt = $"Import {parsed.Entries.Count} downloads? Queued items may start after import. {paused} paused item{(paused == 1 ? " stays" : "s stay")} paused.";
        if (VesperMessageBox.Show(owner, prompt, "Import download list", MessageBoxButtons.YesNo,
                MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        int added = 0;
        int duplicates = 0;
        int errorCount = 0;
        var problems = new List<string>();
        var importedQueuedJobs = new List<Guid>();
        for (int i = 0; i < parsed.Entries.Count; i++)
        {
            DownloadListEntry entry = parsed.Entries[i];
            AddResult result;
            try
            {
                result = _engine.Add(new AddRequest(entry.Url, DestinationFolder: ImportSiteFolder(_prefs, entry),
                    StartNow: false, Kind: entry.Kind, InitiallyPaused: true));
            }
            catch (IOException ex)
            {
                errorCount++;
                problems.Add($"Import stopped at entry {i + 1}: {ex.Message}");
                break;
            }
            if (result.Status == AddStatus.Added)
            {
                added++;
                if (entry.State == DownloadListState.Queued) importedQueuedJobs.Add(result.JobId);
            }
            else if (result.Status == AddStatus.Duplicate)
                duplicates++;
            else
            {
                errorCount++;
                if (problems.Count < 8) problems.Add($"Entry {i + 1}: {result.Message}");
            }
        }

        if (errorCount == 0)
        {
            foreach (Guid id in importedQueuedJobs)
            {
                try { _engine.Resume(id); }
                catch (IOException ex)
                {
                    errorCount++;
                    problems.Add($"An imported item remains paused because it could not be saved: {ex.Message}");
                    break;
                }
            }
        }

        string summary = $"{added} added; {duplicates} already in the list.";
        if (errorCount > 0)
        {
            summary += "\n\nSome entries were not imported or started. Check the list before retrying:\n"
                + string.Join("\n", problems);
            if (errorCount > problems.Count) summary += $"\nAnd {errorCount - problems.Count} more.";
        }
        VesperMessageBox.Show(owner, summary, "Import download list", MessageBoxButtons.OK,
            errorCount > 0 ? MessageBoxIcon.Information : MessageBoxIcon.None);
    }

    internal static string? ImportSiteFolder(VesperPreferences preferences, DownloadListEntry entry) =>
        SiteRule.ForPage(preferences.SiteRules, entry.Url)?.Folder;

    private void ExportDownloadList(IWin32Window owner)
    {
        if (_engine is null) return;
        DownloadListExportResult export = DownloadListTransfer.CreateExport(_engine.Snapshots());
        if (export.Entries.Count == 0)
        {
            string message = "There are no transferable downloads in the list." + ExportSkipSummary(export);
            VesperMessageBox.Show(owner, message, "Export download list",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var picker = new SaveFileDialog
        {
            Title = "Export download list",
            Filter = "JSON list (*.json)|*.json|CSV list (*.csv)|*.csv",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = "vesper-download-list"
        };
        if (picker.ShowDialog(owner) != DialogResult.OK) return;

        string extension = Path.GetExtension(picker.FileName).ToLowerInvariant();
        if (extension is not (".json" or ".csv"))
        {
            VesperMessageBox.Show(owner, "Choose a .json or .csv filename.", "Export download list",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        try
        {
            string contents = extension == ".csv"
                ? DownloadListTransfer.WriteCsv(export.Entries)
                : DownloadListTransfer.WriteJson(export.Entries);
            File.WriteAllText(picker.FileName, contents, new System.Text.UTF8Encoding(false));
            string summary = $"Exported {export.Entries.Count} download{(export.Entries.Count == 1 ? "" : "s")}. "
                + "Waiting or running items are marked Queued; items needing your action are marked Paused. "
                + "List exports contain links and queue state only; partial files and media plans are not included."
                + ExportSkipSummary(export);
            VesperMessageBox.Show(owner, summary, "Export download list", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.Security.SecurityException or NotSupportedException)
        {
            VesperMessageBox.Show(owner, "The list could not be written: " + ex.Message, "Export download list",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static string ExportSkipSummary(DownloadListExportResult export)
    {
        var messages = new List<string>();
        if (export.NonPortableMediaSelectionSkipped > 0)
            messages.Add($"Skipped {export.NonPortableMediaSelectionSkipped} media selections that cannot be restored from a link.");

        int otherSkipped = export.Skipped - export.NonPortableMediaSelectionSkipped;
        if (otherSkipped > 0)
        {
            var reasons = new List<string>();
            if (export.CompletedSkipped > 0) reasons.Add($"{export.CompletedSkipped} completed");
            if (export.BrowserOwnedSkipped > 0) reasons.Add($"{export.BrowserOwnedSkipped} Chrome-owned");
            if (export.UnsupportedSkipped > 0) reasons.Add($"{export.UnsupportedSkipped} unsupported");
            if (export.UnsafeUrlSkipped > 0) reasons.Add($"{export.UnsafeUrlSkipped} with a URL that may contain access credentials");
            if (export.DuplicateSkipped > 0) reasons.Add($"{export.DuplicateSkipped} duplicate links");
            if (export.LimitSkipped > 0) reasons.Add($"{export.LimitSkipped} over the export limit");
            string itemCount = otherSkipped == 1 ? "1 other item was omitted" : $"{otherSkipped} other items were omitted";
            messages.Add($"{itemCount}: {string.Join(", ", reasons)}.");
        }

        return messages.Count == 0 ? "" : " " + string.Join(" ", messages);
    }

    private static bool TryReadDownloadListFile(string path, out string contents, out string error)
    {
        contents = "";
        error = "";
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length <= 0)
            {
                error = "The list file is empty.";
                return false;
            }
            if (stream.Length > DownloadListTransfer.MaxInputBytes)
            {
                error = "The list is too large to import.";
                return false;
            }

            byte[] bytes = new byte[DownloadListTransfer.MaxInputBytes + 1];
            int total = 0;
            while (total < bytes.Length)
            {
                int read = stream.Read(bytes, total, bytes.Length - total);
                if (read == 0) break;
                total += read;
            }
            if (total > DownloadListTransfer.MaxInputBytes)
            {
                error = "The list is too large to import.";
                return false;
            }

            contents = new System.Text.UTF8Encoding(false, true).GetString(bytes, 0, total);
            return true;
        }
        catch (System.Text.DecoderFallbackException)
        {
            error = "The list is not valid UTF-8 text.";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.Security.SecurityException or NotSupportedException)
        {
            error = "The list could not be read: " + ex.Message;
            return false;
        }
    }

    private void RevealDownload(JobSnapshot snapshot)
    {
        if (snapshot.IsUnacceptedBrowserCapture) return;
        if (_items.TryGetValue(snapshot.Id, out DownloadItem? item))
        {
            JobStatus previousStatus = item.Status;
            string previousName = item.Name;
            long previousSize = item.SizeBytes;
            DateTime previousCreated = item.CreatedUtc;
            item.UpdateFrom(snapshot);
            if (previousStatus != item.Status || SortKeyChanged(item, previousStatus, previousName, previousSize, previousCreated))
                InvalidateSortedFilterItems();
        }
        else
        {
            _items[snapshot.Id] = item = DownloadItem.From(snapshot);
            InvalidateSortedFilterItems();
        }
        _search.Clear();
        _filter.SelectedIndex = 0;
        RefreshList();
        _grid.Reveal(item.Id);
    }

    private async void OpenSettings()
    {
        if (_engine is null) { PreviewSettingsRequested?.Invoke(); return; }
        using var dialog = new SettingsForm(_prefs, _engine, ImportDownloadList, ExportDownloadList);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        VesperPreferences updated = dialog.Result;
        bool restartNeeded = updated.AllowPrivateNetworks != _prefs.AllowPrivateNetworks
            || updated.ProxyMode != _prefs.ProxyMode || updated.ProxyAddress != _prefs.ProxyAddress
            || updated.EnableAdaptiveHttp2 != _prefs.EnableAdaptiveHttp2;
        bool disabledPowerAction = (_prefs.SleepWhenQueueFinishes && !updated.SleepWhenQueueFinishes)
            || (_prefs.ShutdownWhenQueueFinishes && !updated.ShutdownWhenQueueFinishes);
        if (_torrents is not null && (updated.PauseOnMeteredNetwork
            || !string.Equals(updated.ProxyMode, "Direct", StringComparison.OrdinalIgnoreCase)))
        {
            _torrentOperation?.Cancel();
            foreach (var torrent in _torrents.Views())
                if (torrent.State is not (MonoTorrent.Client.TorrentState.Stopped or MonoTorrent.Client.TorrentState.Paused))
                    await ControlTorrentAsync(torrent.Record.Id, false);
        }
        CopyPreferences(updated, _prefs);
        if (disabledPowerAction) CancelQueueCompletionPrompt();

        BuildRateOptions();
        if (SettingsStore.Save(_prefs) is { } saveError)
            VesperMessageBox.Show(this, "Settings could not be saved and will be lost when VESPER closes:\n" + saveError, "Settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        EngineHost.Apply(_engine, _prefs);        // network policy, limits and queue rules update
        await SyncUnifiedBandwidthAndScheduleAsync();
        ApplyAppearance();
        RefreshList();
        if (restartNeeded)
            VesperMessageBox.Show(this, "Network access, proxy and HTTP protocol changes apply the next time VESPER starts.", "Settings", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    internal static void CopyPreferences(VesperPreferences from, VesperPreferences to)
    {
        to.Theme = from.Theme; to.Density = from.Density; to.Motion = from.Motion; to.Botanical = from.Botanical;
        to.ShowMissingCompleted = from.ShowMissingCompleted; to.CategoryFolders = from.CategoryFolders; to.DefaultFolder = from.DefaultFolder;
        to.FileNameTemplate = from.FileNameTemplate;
        to.SiteRules = SiteRule.Normalize(from.SiteRules);
        to.ConcurrentTransfers = from.ConcurrentTransfers; to.GlobalRateLimitKbs = from.GlobalRateLimitKbs;
        to.ConcurrentDownloadsPerHost = from.ConcurrentDownloadsPerHost;
        to.PerTransferRateLimitKbs = from.PerTransferRateLimitKbs; to.BandwidthPresetsKbs = [.. from.BandwidthPresetsKbs];
        to.MaxConnectionsPerJob = from.MaxConnectionsPerJob; to.NotifyOnFinish = from.NotifyOnFinish; to.WatchClipboard = from.WatchClipboard;
        to.PlayCompletionSound = from.PlayCompletionSound;
        to.FlashTaskbarOnCompletion = from.FlashTaskbarOnCompletion;
        to.OpenFolderWhenQueueFinishes = from.OpenFolderWhenQueueFinishes;
        to.SleepWhenQueueFinishes = from.SleepWhenQueueFinishes;
        to.ShutdownWhenQueueFinishes = from.ShutdownWhenQueueFinishes;
        to.PreventSleep = from.PreventSleep; to.PauseOnMeteredNetwork = from.PauseOnMeteredNetwork;
        to.CloseToTray = from.CloseToTray; to.AllowPrivateNetworks = from.AllowPrivateNetworks;
        to.EnableAdaptiveHttp2 = from.EnableAdaptiveHttp2;
        to.ProxyMode = from.ProxyMode; to.ProxyAddress = from.ProxyAddress; to.ScheduleEnabled = from.ScheduleEnabled;
        to.ScheduleStart = from.ScheduleStart; to.ScheduleEnd = from.ScheduleEnd; to.BrowserAction = from.BrowserAction;
        to.BrowserDeveloperDiagnostics = from.BrowserDeveloperDiagnostics;
    }

    // row context menu: built once, reused, only availability changes per right-click

    private void BuildMenuOnce()
    {
        void Add(string text, VesperIcon icon, Action<JobSnapshot> action)
        {
            var command = new ToolStripMenuItem(text);
            command.Click += (_, _) =>
            {
                if (_menuTarget is not { } target) return;
                if (target.TorrentParentId is Guid parentId && target.TorrentFile is { } file)
                {
                    if (text == "Details") _ = EditTorrentAsync(parentId);
                    else if (text == "Open containing folder") OpenTorrentFolder(target);
                    else if (text == "Exclude file") _ = SetTorrentFilePriorityAsync(parentId, file.Path, MonoTorrent.Priority.DoNotDownload);
                    else if (text == "File priority · High") _ = SetTorrentFilePriorityAsync(parentId, file.Path, MonoTorrent.Priority.High);
                    else if (text == "File priority · Normal") _ = SetTorrentFilePriorityAsync(parentId, file.Path, MonoTorrent.Priority.Normal);
                    else if (text == "File priority · Low") _ = SetTorrentFilePriorityAsync(parentId, file.Path, MonoTorrent.Priority.Low);
                }
                else if (target.Torrent is not null)
                {
                    if (text == "Details") _ = EditTorrentAsync(target.Id);
                    else if (text == "Expand / collapse files") ToggleTorrentExpansion(target);
                    else if (text == "Pause") _ = ControlTorrentAsync(target.Id, false);
                    else if (text == "Resume") _ = ControlTorrentAsync(target.Id, true);
                    else if (text is "Cancel download" or "Remove from list…") _ = RemoveTorrentAsync(target.Id, text == "Cancel download");
                    else if (text is "Open file" or "Open containing folder") OpenTorrentFolder(target);
                }
                else if (target.BrowserFile is not null)
                {
                    if (text == "Pause") ControlBrowserDownload(target, "pause");
                    else if (text == "Resume") ControlBrowserDownload(target, "resume");
                    else if (text == "Cancel download") ControlBrowserDownload(target, "cancel");
                }
                else if (target.Snapshot is { } snapshot) action(snapshot);
            };
            _menuCommands.Add(text, command);
            _menuSymbols.Add(command, icon);
            _rowMenu.Items.Add(command);
        }

        Add("Details", VesperIcon.Info, s => { if (_menuTarget is { } t) ShowDetails(t); });
        Add("Expand / collapse files", VesperIcon.Layers, _ => {});
        Add("File priority · High", VesperIcon.Queue, _ => {});
        Add("File priority · Normal", VesperIcon.Queue, _ => {});
        Add("File priority · Low", VesperIcon.Queue, _ => {});
        Add("Exclude file", VesperIcon.Close, _ => {});
        Add("Open file", VesperIcon.File, s => _actions?.Open(s));
        Add("Open containing folder", VesperIcon.Folder, s => _actions?.ShowFolder(s));
        Add("Locate file…", VesperIcon.Folder, s => _actions?.Locate(s));
        Add("Pause", VesperIcon.Pause, s => _engine?.Pause(s.Id));
        Add("Resume", VesperIcon.Play, s => _engine?.Resume(s.Id));
        Add("Stop and keep", VesperIcon.Check, s => { _engine?.StopAndKeepLive(s.Id); });
        Add("Start now", VesperIcon.Play, s => _engine?.StartNow(s.Id));
        Add("Replace link…", VesperIcon.Link, s => _actions?.ReplaceLink(s));
        Add("Resume anyway…", VesperIcon.Play, s => _actions?.ApproveUnverified(s));
        Add("Start over…", VesperIcon.Refresh, s => _actions?.StartOver(s));

        _bandwidthMenu = new ToolStripMenuItem("Bandwidth · Unlimited");
        _menuSymbols.Add(_bandwidthMenu, VesperIcon.Gauge);
        _rowMenu.Items.Add(_bandwidthMenu);

        _priorityMenu = new ToolStripMenuItem("Priority · Normal");
        _menuSymbols.Add(_priorityMenu, VesperIcon.Queue);
        _rowMenu.Items.Add(_priorityMenu);
        foreach ((string label, JobPriority priority) in new[] { ("High", JobPriority.High), ("Normal", JobPriority.Normal), ("Low", JobPriority.Low) })
        {
            var option = new ToolStripMenuItem(label);
            option.Click += (_, _) => { if (_menuTarget?.Snapshot is { } s) _engine?.SetPriority(s.Id, priority); };
            _priorityOptions.Add((option, priority));
            _priorityMenu.DropDownItems.Add(option);
        }
        _priorityMenu.DropDownItems.Add(new ToolStripSeparator());
        var top = new ToolStripMenuItem("Move to top of queue");
        top.Click += (_, _) => { if (_menuTarget?.Snapshot is { } s) _engine?.MoveInQueue(s.Id, QueueMove.Top); };
        _priorityMenu.DropDownItems.Add(top);

        Add("Verify integrity…", VesperIcon.Check, s => _actions?.Verify(s));
        Add("Copy source URL", VesperIcon.Clipboard, s => _actions?.CopyUrl(s));
        Add("Rename entry…", VesperIcon.Pencil, s => _actions?.Rename(s));
        _rowMenu.Items.Add(new ToolStripSeparator());
        Add("Cancel download", VesperIcon.Close, s => { if (_actions is { } actions) _ = actions.CancelAsync(s); });
        Add("Remove from list…", VesperIcon.RemoveList, s => _actions?.Remove([s]));
        Add("Delete downloaded file…", VesperIcon.Trash, s => _actions?.DeleteFile(s));
        BuildRateOptions();
    }

    private void BuildRateOptions()
    {
        ToolStripItem[] previous = _bandwidthMenu.DropDownItems.Cast<ToolStripItem>().ToArray();
        foreach (ToolStripItem item in previous)
            if (item is ToolStripMenuItem command) _menuSymbols.Remove(command);
        _bandwidthMenu.DropDownItems.Clear();
        foreach (ToolStripItem item in previous) item.Dispose();
        _rateOptions.Clear();

        void AddRate(string label, long bytesPerSecond)
        {
            var option = new ToolStripMenuItem(label);
            option.Click += (_, _) => { if (_menuTarget?.Snapshot is { } s) _engine?.SetSpeedLimit(s.Id, bytesPerSecond); };
            _rateOptions.Add(option);
            _bandwidthMenu.DropDownItems.Add(option);
        }
        AddRate("Unlimited", 0);
        foreach (int kb in _prefs.BandwidthPresetsKbs.Distinct().Order())
            AddRate(kb % 1000 == 0 ? $"{kb / 1000} MB/s" : $"{kb} KB/s", kb * 1000L);
        _bandwidthMenu.DropDownItems.Add(new ToolStripSeparator());
        var custom = new ToolStripMenuItem("Custom limit…");
        custom.Click += (_, _) => { if (_menuTarget?.Snapshot is { } s) _actions?.CustomLimit(s); };
        _menuSymbols[custom] = VesperIcon.Pencil;
        _bandwidthMenu.DropDownItems.Add(custom);
    }

    private void RefreshMenuStyle()
    {
        int dpi = _rowMenu.DeviceDpi;
        VesperMenuTheme.ApplyFormatted(_rowMenu, _colors, itemWidth: 226, dpi: dpi, prepareItems: () =>
        {
            foreach (var (item, symbol) in _menuSymbols)
            {
                if (item.IsDisposed) continue;
                item.Image = VesperMenuTheme.IconImage(symbol, _colors, dpi);
                item.ImageScaling = ToolStripItemImageScaling.None;
            }
        });
    }

    /// <summary>Only toggles items whose availability actually changed; toggling all of them forced repeated menu layout.</summary>
    private void ConfigureRowMenu(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_menuTarget?.TorrentFile is { } file)
        {
            foreach (var (name, command) in _menuCommands)
                command.Available = name is "Details" or "Open containing folder" or "File priority · High" or "File priority · Normal" or "File priority · Low"
                    || name == "Exclude file" && file.Priority != MonoTorrent.Priority.DoNotDownload;
            _bandwidthMenu.Available = _priorityMenu.Available = false;
            return;
        }
        if (_menuTarget?.Torrent is { } torrent)
        {
            foreach (var (name, command) in _menuCommands)
                command.Available = name is "Details" or "Remove from list…" or "Open containing folder" or "Expand / collapse files"
                    || name == "Cancel download" && _menuTarget.Status is JobStatus.Downloading or JobStatus.Resolving or JobStatus.Paused or JobStatus.Queued
                    || name == "Pause" && _menuTarget.Status is JobStatus.Downloading or JobStatus.Resolving
                    || name == "Resume" && _menuTarget.Status is JobStatus.Paused or JobStatus.Failed;
            _bandwidthMenu.Available = _priorityMenu.Available = false;
            return;
        }
        if (_menuTarget?.BrowserFile is { } browser)
        {
            foreach (var (name, command) in _menuCommands)
                command.Available = name == "Cancel download" || name == "Pause" && !browser.Paused
                    || name == "Resume" && browser.Paused && browser.CanResume;
            _bandwidthMenu.Available = _priorityMenu.Available = false;
            return;
        }
        if (_menuTarget?.Snapshot is not { } s) { e.Cancel = true; return; }

        bool fileAvailable = s.State == JobState.Completed && !s.FileMissing;
        bool unfinished = s.State is not (JobState.Completed or JobState.Cancelled);
        _menuCommands["Replace link…"].Text = DownloadActionEligibility.ReplacementLabel(s) + "…";
        foreach (var (name, command) in _menuCommands)
        {
            bool available = name switch
            {
                "Details" or "Rename entry…" => true,
                "Remove from list…" => s.State == JobState.Completed,
                "Cancel download" => CanCancel(s),
                "Copy source URL" => s.Kind != JobKind.BrowserFile,
                "Delete downloaded file…" => fileAvailable && s.Kind != JobKind.BrowserFile,
                "Open file" => DownloadActionEligibility.CanOpenFile(s),
                "Open containing folder" => DownloadActionEligibility.CanShowFolder(s),
                "Verify integrity…" => fileAvailable && s.Kind != JobKind.BrowserFile,
                "Locate file…" => DownloadActionEligibility.CanLocateFile(s),
                "Pause" => s.State is JobState.Resolving or JobState.Downloading or JobState.Queued or JobState.WaitingForNetwork or JobState.WaitingForRetry,
                "Resume" => DownloadActionEligibility.CanResume(s),
                "Stop and keep" => !s.IsCleanupPending && s.IsLiveRecording && s.State is not (JobState.Completed or JobState.Finalizing or JobState.Verifying or JobState.Converting),
                "Start now" => !s.IsCleanupPending && s.State is (JobState.Queued or JobState.Paused or JobState.WaitingForRetry or JobState.WaitingForNetwork),
                "Replace link…" => DownloadActionEligibility.CanReplaceOrRefresh(s),
                "Resume anyway…" => s.State == JobState.NeedsAttention && s.Reason == "no-validator",
                "Start over…" => DownloadActionEligibility.CanStartOver(s),
                _ => false
            };
            if (command.Available != available) command.Available = available;
        }

        bool tunable = unfinished && s.State is not (JobState.Suspect or JobState.Finalizing or JobState.Verifying or JobState.Converting);
        if (_bandwidthMenu.Available != tunable) _bandwidthMenu.Available = tunable;
        if (_priorityMenu.Available != tunable) _priorityMenu.Available = tunable;

        string rateLabel = $"Bandwidth · {_menuTarget.RateCap}";
        if (_bandwidthMenu.Text != rateLabel) _bandwidthMenu.Text = rateLabel;
        foreach (var option in _rateOptions)
        {
            bool selected = option.Text == _menuTarget.RateCap;
            if (option.Checked != selected) option.Checked = selected;
        }
        string priorityLabel = $"Priority · {s.Priority}";
        if (_priorityMenu.Text != priorityLabel) _priorityMenu.Text = priorityLabel;
        foreach (var (item, priority) in _priorityOptions)
        {
            bool selected = priority == s.Priority;
            if (item.Checked != selected) item.Checked = selected;
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keys)
    {
        if (keys == (Keys.Control | Keys.N)) { AddDownload(); return true; }
        if (keys == (Keys.Control | Keys.T)) { OpenTorrentFile(); return true; }
        if (keys == (Keys.Control | Keys.F)) { _grid.ClearChecks(); _search.Focus(); return true; }
        if (_grid.ContainsFocus && keys == (Keys.Control | Keys.A)) { _grid.CheckAllVisible(); return true; }
        if (_grid.ContainsFocus && keys == Keys.Escape) { _grid.ClearChecks(); return true; }
        return base.ProcessCmdKey(ref msg, keys);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        _grid.ApplyAppearance(_colors, _prefs.Density);
        RefreshMenuStyle();
        ApplyTrayAppearance();
        LayoutMast();
        LayoutToolbar();
        LayoutSelectionToolbar();
    }
}
