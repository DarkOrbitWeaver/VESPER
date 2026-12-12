using MonoTorrent;
using MonoTorrent.Client;
using Vesper.Engine;

namespace VESPER;

public partial class Form1
{
    private TorrentTransfers? _torrents;
    private readonly Dictionary<(Guid Parent, string Path), DownloadItem> _torrentChildren = [];
    private System.Windows.Forms.Timer? _torrentTimer;
    private bool _torrentBusy, _torrentTick, _torrentClosing, _torrentRestoreStarted;
    private CancellationTokenSource? _torrentOperation;

    private TorrentTransfers Torrents()
    {
        if (_torrents is not null) return _torrents;
        // No torrent engine or polling is created for an HTTP-only profile.
        _torrents = new TorrentTransfers(EngineHost.DataDirectory,
            string.Equals(_prefs.ProxyMode, "Direct", StringComparison.OrdinalIgnoreCase),
            (int)Math.Clamp((long)_prefs.GlobalRateLimitKbs * 1000L, 0, int.MaxValue),
            allowPrivateNetworks: _prefs.AllowPrivateNetworks);
        _torrentTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _torrentTimer.Tick += async (_, _) =>
        {
            if (_torrentTick || _torrentClosing) return;
            _torrentTick = true;
            try
            {
                await _torrents.StopCompletedAsync();
                await SyncUnifiedBandwidthAndScheduleAsync();
                UpdateTorrentRows();
            }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex.Message, "Torrent update"); }
            finally { _torrentTick = false; }
        };
        return _torrents;
    }

    private async Task SyncUnifiedBandwidthAndScheduleAsync()
    {
        if (_engine is null || _torrentClosing) return;
        long globalLimit = Math.Max(0, (long)_prefs.GlobalRateLimitKbs * 1000L);
        if (_torrents is null)
        {
            _engine.SetEffectiveGlobalLimit(globalLimit);
            return;
        }
        bool scheduleOpen = _engine.IsScheduleOpenNow() && !_engine.IsMeteredNetworkBlocked()
            && string.Equals(_prefs.ProxyMode, "Direct", StringComparison.OrdinalIgnoreCase);
        await _torrents.ApplyScheduleAsync(scheduleOpen);
        var allocation = BandwidthBudget.Allocate(globalLimit, _engine.ActiveTransferCount, _torrents.ActiveDownloadCount);
        _engine.SetEffectiveGlobalLimit(allocation.HttpBytesPerSecond);
        await _torrents.UpdateRateLimitsAsync(allocation.TorrentDownloadBytesPerSecond);
    }

    private void InitSavedTorrents()
    {
        if (_engine is null || _torrentClosing) return;
        // Existing torrents are restored after the initial window is available.
        if (TorrentTransfers.HasSaved(EngineHost.DataDirectory))
            BeginInvoke((Action)(async () =>
            {
                try
                {
                    if (!string.Equals(_prefs.ProxyMode, "Direct", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Saved torrents require Direct network mode.");
                    var service = Torrents();
                    await service.ApplyScheduleAsync(_engine.IsScheduleOpenNow() && !_engine.IsMeteredNetworkBlocked());
                    await service.RestoreAsync();
                    await SyncUnifiedBandwidthAndScheduleAsync();
                }
                catch (Exception ex) { TorrentError(ex); }
                finally { UpdateTorrentRows(); }
            }));
    }

    private void UpdateTorrentRows()
    {
        if (_torrents is null || _torrentClosing || IsDisposed) return;
        var views = _torrents.Views();
        var ids = views.Select(v => v.Record.Id).ToHashSet();
        var removed = _items.Values.Where(item => item.Torrent is not null && !ids.Contains(item.Id)).Select(item => item.Id).ToArray();
        bool structure = removed.Length > 0;
        foreach (Guid id in removed)
        {
            _items.Remove(id);
            foreach (var key in _torrentChildren.Keys.Where(key => key.Parent == id).ToArray()) _torrentChildren.Remove(key);
        }
        var changed = new List<Guid>();
        foreach (var view in views)
        {
            if (!_items.TryGetValue(view.Record.Id, out var row))
            {
                _items[view.Record.Id] = row = new DownloadItem { Id = view.Record.Id };
                structure = true;
            }
            var old = row.Status;
            long oldSize = row.SizeBytes;
            row.UpdateFromTorrent(view);
            structure |= old != row.Status || oldSize != row.SizeBytes;
            changed.Add(row.Id);
            if (row.TorrentExpanded)
                foreach (var child in TorrentChildRows(view)) changed.Add(child.Id);
        }
        if (removed.Length > 0) _grid.PruneChecks(_items.Keys);
        if (structure) { InvalidateSortedFilterItems(); RefreshList(); }
        else if (!_presentationSuspended && changed.Count > 0)
        {
            if (Visible) _grid.RefreshRows(changed, id => id);
            UpdateFooter();
            UpdateSelectedTools();
        }
        if (_prefs.PreventSleep)
            EngineHost.HoldAwake(_engine?.HasActiveJobs == true || HasActiveTorrents());
        if (_torrents.HasScheduleHeld || views.Any(v => v.State is not (TorrentState.Stopped or TorrentState.Paused or TorrentState.Error)))
            _torrentTimer?.Start();
        else _torrentTimer?.Stop();
    }

    private IEnumerable<DownloadItem> TorrentChildRows(TorrentView view)
    {
        foreach (var file in view.Files)
        {
            var key = (view.Record.Id, file.Path);
            if (!_torrentChildren.TryGetValue(key, out var row))
                _torrentChildren[key] = row = new DownloadItem { Id = Guid.NewGuid() };
            row.UpdateTorrentFile(view, file);
            yield return row;
        }
    }

    private IReadOnlyList<DownloadItem> ExpandTorrentRows(IReadOnlyList<DownloadItem> rows)
    {
        if (_torrents is null || _torrentChildren.Count == 0 && !rows.Any(row => row.TorrentExpanded)) return rows;
        var expanded = new List<DownloadItem>(rows.Count);
        foreach (var row in rows)
        {
            expanded.Add(row);
            if (row.TorrentExpanded && row.Torrent is { } view) expanded.AddRange(TorrentChildRows(view));
        }
        return expanded;
    }

    private void ToggleTorrentExpansion(DownloadItem row)
    {
        row.TorrentExpanded = !row.TorrentExpanded;
        if (!row.TorrentExpanded)
            foreach (var key in _torrentChildren.Keys.Where(key => key.Parent == row.Id).ToArray()) _torrentChildren.Remove(key);
        RefreshList();
    }

    private async Task SetTorrentFilePriorityAsync(Guid id, string path, Priority priority)
    {
        if (_torrents is null || _torrentClosing) return;
        var view = _torrents.Views().FirstOrDefault(v => v.Record.Id == id);
        if (view is null) return;
        var selection = view.Files.ToDictionary(file => file.Path, file => file.Priority);
        selection[path] = priority;
        try
        {
            await _torrents.SetSelectionAsync(id, selection, view.Record.Seed);
            if (view.Complete && priority != Priority.DoNotDownload
                && view.Files.Any(file => file.Path == path && file.Percent < 100))
                await ControlTorrentAsync(id, true);
        }
        catch (Exception ex) { TorrentError(ex); }
        finally { UpdateTorrentRows(); }
    }

    private bool HasActiveTorrents() => _torrentBusy || _torrents is not null && _items.Values.Any(item => item.Torrent is { } view
        && view.State is not (TorrentState.Stopped or TorrentState.Paused or TorrentState.Error));
    private bool HasUnfinishedTorrents() => _torrentBusy || _torrents is not null && _items.Values.Any(item => item.Torrent is { } view
        && (!view.Complete || view.State == TorrentState.Seeding));

    private void TorrentError(Exception ex)
    {
        if (!IsDisposed && !_torrentClosing)
            VesperMessageBox.Show(this, ex.Message, "Torrent", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static string[] TorrentPaths(IDataObject? data) => data?.GetData(DataFormats.FileDrop) is string[] paths
        ? paths.Where(path => Path.GetExtension(path).Equals(".torrent", StringComparison.OrdinalIgnoreCase)).Take(32).ToArray() : [];

    private async void OpenTorrentFile()
    {
        using var picker = new OpenFileDialog { Title = "Open torrent", Filter = "Torrent files (*.torrent)|*.torrent", Multiselect = true };
        if (picker.ShowDialog(this) == DialogResult.OK)
            foreach (string path in picker.FileNames) await AddTorrentAsync(path, _prefs.DefaultFolder, true);
    }

    internal bool RequestTorrentFromBrowser(string address, string? page)
    {
        if (IsDisposed || _exiting || !IsHandleCreated || _engine is null || _torrentBusy) return false;
        if (!TorrentTransfers.IsMagnet(address) && !UrlPolicy.TryParse(address, out _, out _)) return false;
        if (SiteRule.ForPage(SiteRule.Normalize(_prefs.SiteRules), page)?.NeverCapture == true
            || SiteRule.ForPage(SiteRule.Normalize(_prefs.SiteRules), address)?.NeverCapture == true) return false;
        try
        {
            BeginInvoke((Action)(async () =>
            {
                ShowFromTray();
                if (_torrentBusy) { TorrentError(new InvalidOperationException("Finish the open torrent dialog first.")); return; }
                await AddTorrentAsync(address, _prefs.DefaultFolder, true, remoteMetadata: true);
            }));
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }
    internal bool RequestTorrentFromShell(string operand)
    {
        if (IsDisposed || _exiting || !IsHandleCreated || _engine is null || _torrentBusy
            || !TorrentShellActivation.Valid(operand)) return false;
        try
        {
            BeginInvoke((Action)(async () =>
            {
                ShowFromTray();
                if (_torrentBusy) { TorrentError(new InvalidOperationException("Finish the open torrent dialog first.")); return; }
                await AddTorrentAsync(operand, _prefs.DefaultFolder, true);
            }));
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    internal async Task OpenTorrentFromHistoryAsync(string path)
    {
        if (_torrentBusy) { TorrentError(new InvalidOperationException("Finish the open torrent dialog first.")); return; }
        ShowFromTray();
        await AddTorrentAsync(path, _prefs.DefaultFolder, true);
    }

    private bool _torrentPrivacyAcknowledged;

    private async Task AddTorrentAsync(string source, string folder, bool start, bool remoteMetadata = false)
    {
        if (_engine is null || _torrentClosing || _torrentBusy) return;
        if (_engine.IsMeteredNetworkBlocked())
        {
            TorrentError(new InvalidOperationException("Torrent transfers are currently paused by the metered-network rule."));
            return;
        }
        if (!string.Equals(_prefs.ProxyMode, "Direct", StringComparison.OrdinalIgnoreCase))
        {
            TorrentError(new InvalidOperationException("Torrents use direct peer connections, not the HTTP proxy. Switch to Direct network mode and restart VESPER if you want to use torrents."));
            return;
        }
        if (TorrentTransfers.IsMagnet(source) && !_torrentPrivacyAcknowledged)
        {
            if (VesperMessageBox.Show(this, "BitTorrent peers and trackers can see your network address. Continue with torrent metadata lookup?",
                "Open torrent", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2, actionText: "Continue") != DialogResult.Yes) return;
            _torrentPrivacyAcknowledged = true;
        }
        _torrentBusy = true;
        CancelQueueCompletionPrompt();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        _torrentOperation = cancel;
        TorrentMetadataForm? waiting = null;
        Exception? problem = null;
        try
        {
            var service = Torrents();
            await service.RestoreAsync();
            byte[] bytes;
            if (TorrentTransfers.IsMagnet(source) || TorrentTransfers.IsTorrentUrl(source) || remoteMetadata)
            {
                waiting = new TorrentMetadataForm(_colors, TorrentTransfers.IsMagnet(source), cancel, () => service.Discovery);
                waiting.CenterOn(this);
                waiting.Show(this);
                bytes = TorrentTransfers.IsMagnet(source)
                    ? await service.ResolveMagnetAsync(source, cancel.Token)
                    : await _engine.ReadTorrentMetadataAsync(source, cancel.Token);
                waiting.Finish(); waiting.Dispose(); waiting = null;
            }
            else
            {
                await using var stream = File.OpenRead(source);
                bytes = await TorrentTransfers.ReadMetadataAsync(stream, cancel.Token);
            }
            cancel.Token.ThrowIfCancellationRequested();
            // The deadline applies to acquisition, not time spent selecting files.
            cancel.CancelAfter(Timeout.InfiniteTimeSpan);
            var metadata = Torrent.Load(bytes);
            TorrentTransfers.ValidateMetadata(metadata);
            if (IsDisposed || _torrentClosing || cancel.IsCancellationRequested) return;
            using var picker = new TorrentFilesForm(metadata.Name, metadata.Files.Select(file =>
                new TorrentFileView(file.Path, file.Length, Priority.Normal, 0)).ToArray(), folder, _prefs);
            if (picker.ShowDialog(this) != DialogResult.OK || _torrentClosing || cancel.IsCancellationRequested) return;
            await service.ApplyScheduleAsync(_engine.IsScheduleOpenNow() && !_engine.IsMeteredNetworkBlocked());
            await service.AddAsync(bytes, picker.Destination, picker.Selection, start, picker.Seed);
            await SyncUnifiedBandwidthAndScheduleAsync();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            bool timedOut = waiting is { UserCancelled: false } && !_torrentClosing;
            if (timedOut)
                problem = new TimeoutException("Torrent metadata was not available within three minutes. Try again when peers or the source are available.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!cancel.IsCancellationRequested) problem = ex;
        }
        finally
        {
            if (_torrents is { } torrents && !_torrentClosing)
            {
                try { await torrents.ReleaseUnusedClientAsync(); }
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex.Message, "Torrent idle cleanup"); }
            }
            if (waiting is not null) { waiting.Finish(); waiting.Dispose(); }
            _torrentOperation = null;
            _torrentBusy = false;
            UpdateTorrentRows();
            if (problem is not null) TorrentError(problem);
        }
    }

    private async Task EditTorrentAsync(Guid id)
    {
        if (_torrentBusy || _torrents is null) return;
        var view = _torrents.Views().FirstOrDefault(v => v.Record.Id == id);
        if (view is null) return;
        _torrentBusy = true;
        try
        {
            using var picker = new TorrentFilesForm(view.Record.Name, view.Files, view.Record.Destination, _prefs, true, view.Record.Seed);
            if (picker.ShowDialog(this) == DialogResult.OK)
            {
                await _torrents.SetSelectionAsync(id, picker.Selection, picker.Seed);
                if (view.Complete && picker.Selection.Any(pair => pair.Value != Priority.DoNotDownload
                    && view.Files.Any(file => file.Path == pair.Key && file.Percent < 100)))
                    await ControlTorrentAsync(id, true);
            }
        }
        catch (Exception ex) { TorrentError(ex); }
        finally { _torrentBusy = false; UpdateTorrentRows(); }
    }

    private async Task ControlTorrentAsync(Guid id, bool start)
    {
        if (_torrents is null || _engine is null || _torrentClosing) return;
        try
        {
            if (start)
            {
                if (_engine.IsMeteredNetworkBlocked() || !string.Equals(_prefs.ProxyMode, "Direct", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Torrent peer transfers require an allowed network and Direct mode.");
                CancelQueueCompletionPrompt();
            }
            await _torrents.ControlAsync(id, start);
            await SyncUnifiedBandwidthAndScheduleAsync();
        }
        catch (Exception ex) { TorrentError(ex); }
        finally { UpdateTorrentRows(); }
    }

    private async Task RemoveTorrentAsync(Guid id, bool cancel = false)
    {
        if (_torrents is null || _torrentClosing) return;
        if (VesperMessageBox.Show(this, cancel ? "Cancel this torrent and remove it from the list? Existing files will be kept." : "Remove this torrent from VESPER? Its existing files will be kept.",
            cancel ? "Cancel torrent" : "Remove torrent", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2, actionText: cancel ? "Stop download" : "Remove") != DialogResult.Yes) return;
        try
        {
            await _torrents.RemoveAsync(id);
            await _torrents.ReleaseUnusedClientAsync();
            await SyncUnifiedBandwidthAndScheduleAsync();
        }
        catch (Exception ex) { TorrentError(ex); }
        finally { UpdateTorrentRows(); }
    }

    private void OpenTorrentFolder(DownloadItem row)
    {
        try
        {
            TorrentTransfers.EnsureUnlinked(row.Destination);
            if (Directory.Exists(row.Destination))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(row.Destination) { UseShellExecute = true });
        }
        catch (Exception ex) { TorrentError(ex); }
    }

    private async Task CloseTorrentsAsync()
    {
        if (_torrentClosing) return;
        _torrentClosing = true;
        _torrentOperation?.Cancel();
        _torrentTimer?.Stop(); _torrentTimer?.Dispose();
        if (_torrents is null) return;
        try { await _torrents.DisposeAsync(); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex.Message, "Torrent shutdown"); }
    }

    private async Task FinishTorrentShutdownAsync()
    {
        await CloseTorrentsAsync();
        if (!IsDisposed) Close();
    }
}
