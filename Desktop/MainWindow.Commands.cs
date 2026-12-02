using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Vesper.Engine;
using static VESPER.Dialogs;

namespace VESPER;

internal sealed partial class MainWindow
{
    private async void AddClicked(object? sender, RoutedEventArgs e) => await AddDownloadAsync();
    private async void SettingsClicked(object? sender, RoutedEventArgs e) => await OpenSettingsAsync();
    private async void FileDetailsClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadItem row }) await OpenDetailsAsync(row);
    }

    private void PrepareFileDrag(object? sender, PointerPressedEventArgs e)
    {
        _fileDrag = null;
        if (!e.GetCurrentPoint(Downloads).Properties.IsLeftButtonPressed || e.Source is not Control source) return;
        var cell = source.GetSelfAndVisualAncestors().OfType<Grid>().FirstOrDefault(grid => grid.Classes.Contains("file-cell"));
        if (cell?.DataContext is DownloadItem { Snapshot: { } job } row && DownloadActionEligibility.CanOpenFile(job))
            _fileDrag = (row, e.GetPosition(Downloads));
    }

    private async void StartFileDrag(object? sender, PointerEventArgs e)
    {
        if (_fileDrag is not { } drag || !e.GetCurrentPoint(Downloads).Properties.IsLeftButtonPressed) return;
        var delta = e.GetPosition(Downloads) - drag.Start;
        if (Math.Abs(delta.X) < 5 && Math.Abs(delta.Y) < 5) return;
        _fileDrag = null;
        if (_engine?.Snapshot(drag.Item.Id) is not { FinalPath: { Length: > 0 } path } job
            || !DownloadActionEligibility.CanOpenFile(job) || _commands is not { } commands) return;
        var fileCheck = PathSafety.Inspect(path);
        if (!fileCheck.Exists || fileCheck.IsDirectory) return;
        e.Handled = true;
        await commands.Run("Drag download", async () =>
        {
            using var file = await StorageProvider.TryGetFileFromPathAsync(path);
            if (file is null) return;
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile(file));
            await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Copy);
        });
    }

    private async void RowOpened(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control control
            && control.FindAncestorOfType<Button>(includeSelf: true) is null
            && control.FindAncestorOfType<ListBoxItem>()?.DataContext is DownloadItem { Snapshot: { } job }
            && DownloadActionEligibility.CanOpenFile(job) && _commands is { } commands)
            await commands.Run("Open file", () => commands.OpenAsync(job));
    }

    private async void ListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var container = (e.Source as Control)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        var row = container?.DataContext as DownloadItem;
        if (e.Key is Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            int index = container is null ? -1 : Downloads.IndexFromContainer(container);
            int last = Downloads.ItemCount - 1;
            if (last < 0) return;
            int page = Math.Max(1, (int)(Downloads.Bounds.Height / ((container?.Bounds.Height ?? 46) + 1)));
            int next = e.Key switch
            {
                Key.Home => 0,
                Key.End => last,
                Key.Up => index - 1,
                Key.PageUp => index - page,
                Key.PageDown => index + page,
                _ => index + 1
            };
            next = Math.Clamp(next, 0, last);
            Downloads.ScrollIntoView(next);
            Downloads.UpdateLayout();
            Downloads.ContainerFromIndex(next)?.Focus(NavigationMethod.Directional);
        }
        else if (e.Key == Key.Space && row is not null)
            SetSelected(row, !row.IsSelected);
        else if (e.Key == Key.Enter && row is not null)
            await OpenDetailsAsync(row);
        else if (e.Key == Key.Delete && Selected().Length > 0)
            await RemoveSelectedAsync();
        else return;

        e.Handled = true;
    }

    private void HandleWindowKeys(object? sender, KeyEventArgs e)
    {
        bool control = e.KeyModifiers == KeyModifiers.Control;
        if (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.Q)
        {
            OpenQueueMenu();
            e.Handled = true;
        }
        else if (control && e.Key == Key.N)
        {
            e.Handled = true;
            _ = AddDownloadAsync();
        }
        else if (control && e.Key == Key.F)
        {
            ClearSelectedRows();
            Search.Focus();
            e.Handled = true;
        }
        else if (control && e.Key == Key.A && Downloads.IsKeyboardFocusWithin)
        {
            SelectAllVisibleRows();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Downloads.IsKeyboardFocusWithin)
        {
            ClearSelectedRows();
            e.Handled = true;
        }
    }

    private Task OpenDetailsAsync(DownloadItem row) => row.Snapshot is { } job && _commands is { } commands
        ? commands.Run("Download details", () => commands.DetailsAsync(job)) : Task.CompletedTask;

    private async void PauseSelected(object? sender, RoutedEventArgs e) => await ChangeSelectedAsync(false);
    private async void ResumeSelected(object? sender, RoutedEventArgs e) => await ChangeSelectedAsync(true);
    private async void RemoveSelected(object? sender, RoutedEventArgs e) => await RemoveSelectedAsync();

    private Task ChangeSelectedAsync(bool resume) => _commands?.Run(resume ? "Resume" : "Pause", () =>
    {
        foreach (DownloadItem row in Selected())
        {
            if (row.BrowserFile is { } file && row.BrowserProfile is { } profile)
                _browser?.SendBrowserCommand(profile, file.Id, resume ? "resume" : "pause");
            else if (resume) _engine?.Resume(row.Id);
            else _engine?.Pause(row.Id);
        }
    }) ?? Task.CompletedTask;

    private async Task RemoveSelectedAsync()
    {
        if (_commands is null || _engine is null) return;
        var selected = Selected();
        JobSnapshot[] jobs = selected.Select(row => _engine.Snapshot(row.Id)).OfType<JobSnapshot>().ToArray();
        var dialog = new VesperDialog("Manage selected downloads", 520, 245);
        dialog.Body.Children.Add(Text("Remove entries and keep their files, or cancel unfinished downloads and remove saved partial data."));
        dialog.Footer.Children.Add(dialog.CancelButton());
        if (jobs.Length > 0)
            dialog.Footer.Children.Add(Button("Remove from list…", () => dialog.Close("remove")));
        if (jobs.Any(DownloadCommands.CanCancel) || selected.Any(row => row.BrowserFile is not null))
            dialog.Footer.Children.Add(Button("Cancel downloads…", () => dialog.Close("cancel")));
        switch (await Show<string?>(dialog, this))
        {
            case "remove": await _commands.RemoveAsync(jobs); break;
            case "cancel":
                await _commands.CancelAsync(jobs);
                await CancelBrowserRows(selected);
                break;
        }
    }

    private async Task CancelBrowserRows(IEnumerable<DownloadItem> rows)
    {
        var selected = rows.Where(row => row.BrowserFile is not null).ToArray();
        if (selected.Length == 0 || !await Confirm(this, "Cancel browser download", $"Cancel {selected.Length} managed browser download(s)?", "Cancel download"))
            return;
        foreach (DownloadItem row in selected)
            _browser?.SendBrowserCommand(row.BrowserProfile!, row.BrowserFile!.Id, "cancel");
    }

    private MenuItem Menu(string label, Func<Task> action)
    {
        var item = new MenuItem { Header = label };
        (Glyph glyph, string ink) = label switch
        {
            "Details" => (Glyph.Info, "VesperLink"),
            "Open file" => (Glyph.File, "VesperMuted"),
            "Open containing folder" or "Locate file…" => (Glyph.Folder, "VesperAmber"),
            "Pause" or "Pause all" => (Glyph.Pause, "VesperMuted"),
            "Start now" or "Resume" or "Resume all" or "Resume anyway…" => (Glyph.Play, "VesperMutedGreen"),
            "Start over…" => (Glyph.Refresh, "VesperMutedGreen"),
            "Stop and keep" => (Glyph.Check, "VesperMutedGreen"),
            "Copy source URL" => (Glyph.Clipboard, "VesperMuted"),
            "Rename entry…" => (Glyph.Pencil, "VesperMutedGreen"),
            "Remove from list…" => (Glyph.RemoveList, "VesperMutedGreen"),
            "Delete downloaded file…" => (Glyph.Trash, "VesperRed"),
            "Cancel download…" or "Exit VESPER" => (Glyph.Close, "VesperMuted"),
            "Import download list…" or "Export download list…" => (Glyph.Download, "VesperMutedGreen"),
            _ => (Glyph.None, "VesperMuted")
        };
        if (glyph != Glyph.None) item.Icon = VesperGlyph.Create(glyph, 15, ink);
        item.Click += async (_, _) =>
        {
            if (_commands is { } commands) await commands.Run(label, action);
            else await action();
        };
        return item;
    }

    private MenuItem Command(string label, Action action) => Menu(label, () => { action(); return Task.CompletedTask; });

    private void OpenRowMenu(object? sender, ContextRequestedEventArgs e)
    {
        if (_engine is not { } engine || _commands is not { } commands) return;
        var container = (e.Source as Control)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (container?.DataContext is not DownloadItem row)
        {
            OpenQueueMenu();
            e.Handled = true;
            return;
        }
        ContextMenu menu = CreateRowMenu(row, engine, commands);
        if (menu.Items.Count == 0) return;
        menu.Placement = PlacementMode.Pointer;
        menu.Open(container);
        e.Handled = true;
    }

    private void RowMenuClicked(object? sender, RoutedEventArgs e)
    {
        if (_engine is not { } engine || _commands is not { } commands
            || sender is not Control button || button.DataContext is not DownloadItem row) return;
        ContextMenu menu = CreateRowMenu(row, engine, commands);
        if (menu.Items.Count == 0) return;
        menu.Open(button);
    }

    private ContextMenu CreateRowMenu(DownloadItem row, DownloadEngine engine, DownloadCommands commands)
    {
        var menu = new ContextMenu();
        if (row.BrowserFile is { } file && row.BrowserProfile is { } profile)
        {
            if (!file.Paused || file.CanResume)
                menu.Items.Add(Command(file.Paused ? "Resume" : "Pause", () => _browser?.SendBrowserCommand(profile, file.Id, file.Paused ? "resume" : "pause")));
            menu.Items.Add(Menu("Cancel download…", () => CancelBrowserRows([row])));
        }
        else if (engine.Snapshot(row.Id) is { } job)
        {
            menu.Items.Add(Menu("Details", () => commands.DetailsAsync(job)));
            if (DownloadActionEligibility.CanOpenFile(job))
                menu.Items.Add(Menu("Open file", () => commands.OpenAsync(job)));
            if (!job.FileMissing && DownloadActionEligibility.CanShowFolder(job))
                menu.Items.Add(Command("Open containing folder", () => commands.ShowFolder(job)));
            if (DownloadActionEligibility.CanLocateFile(job))
                menu.Items.Add(Menu("Locate file…", () => commands.LocateAsync(job)));
            if (job.State != JobState.Completed)
            {
                if (job.IsActive || job.State is JobState.Queued or JobState.WaitingForNetwork or JobState.WaitingForRetry)
                    menu.Items.Add(Command("Pause", () => engine.Pause(job.Id)));
                if (job.IsLiveRecording) menu.Items.Add(Command("Stop and keep", () => engine.StopAndKeepLive(job.Id)));
                if (DownloadActionEligibility.CanResume(job) || job.State is JobState.Queued or JobState.WaitingForRetry or JobState.WaitingForNetwork)
                {
                    menu.Items.Add(Command("Resume", () => engine.Resume(job.Id)));
                    menu.Items.Add(Command("Start now", () => engine.StartNow(job.Id)));
                }
                if (DownloadActionEligibility.CanReplaceOrRefresh(job))
                    menu.Items.Add(Menu(DownloadActionEligibility.ReplacementLabel(job) + "…", () => commands.RescueAsync(job)));
                if (job.State == JobState.Suspect) menu.Items.Add(Menu("Resume anyway…", () => commands.ApproveAsync(job)));
                if (DownloadActionEligibility.CanStartOver(job)) menu.Items.Add(Menu("Start over…", () => commands.RestartAsync(job)));
                var bandwidth = new MenuItem { Header = "Bandwidth · " + Formatting.RateLimit(job.SpeedLimitBytes), Classes = { "submenu" }, Icon = VesperGlyph.Create(Glyph.Gauge, 15) };
                foreach (int kb in _preferences.BandwidthPresetsKbs.Prepend(0).Distinct().Order())
                    bandwidth.Items.Add(Command(kb == 0 ? "Unlimited" : $"{kb} KB/s", () => engine.SetSpeedLimit(job.Id, kb * 1000L)));
                bandwidth.Items.Add(Menu("Custom limit…", () => commands.LimitAsync(job)));
                menu.Items.Add(bandwidth);
                var priority = new MenuItem { Header = "Priority · " + job.Priority, Classes = { "submenu" }, Icon = VesperGlyph.Create(Glyph.RemoveList, 15) };
                foreach (JobPriority value in Enum.GetValues<JobPriority>())
                    priority.Items.Add(Command(value.ToString(), () => engine.SetPriority(job.Id, value)));
                priority.Items.Add(Command("Move to top of queue", () => engine.MoveInQueue(job.Id, QueueMove.Top)));
                menu.Items.Add(priority);
            }
            if (job.Kind != JobKind.BrowserFile)
                menu.Items.Add(Menu("Copy source URL", () => Clipboard?.SetTextAsync(job.SourceUrl) ?? Task.CompletedTask));
            menu.Items.Add(Menu("Rename entry…", () => commands.RenameAsync(job)));
            menu.Items.Add(new Separator());
            if (DownloadCommands.CanCancel(job)) menu.Items.Add(Menu("Cancel download…", () => commands.CancelAsync([job])));
            menu.Items.Add(Menu("Remove from list…", () => commands.RemoveAsync([job])));
            if (job.State == JobState.Completed && !job.FileMissing)
                menu.Items.Add(Menu("Delete downloaded file…", () => commands.DeleteAsync(job)));
        }
        return menu;
    }

    private void OpenQueueMenu()
    {
        if (_engine is not { } engine || _commands is not { } commands) return;
        var menu = new ContextMenu();
        menu.Items.Add(Command("Pause all", engine.PauseAll));
        menu.Items.Add(Command("Resume all", engine.ResumeAll));
        var rate = new MenuItem { Header = "Queue bandwidth", Classes = { "submenu" }, Icon = VesperGlyph.Create(Glyph.Gauge, 15) };
        foreach (int kb in _preferences.BandwidthPresetsKbs.Prepend(0).Distinct().Order())
            rate.Items.Add(Menu(kb == 0 ? "Unlimited" : $"{kb} KB/s", () => commands.SetGlobalLimitAsync(kb)));
        menu.Items.Add(rate);
        menu.Items.Add(new Separator());
        menu.Items.Add(Menu("Import download list…", () => ImportListAsync(this)));
        menu.Items.Add(Menu("Export download list…", () => ExportListAsync(this)));
        menu.Items.Add(Menu("Exit VESPER", RequestExit));
        menu.Open(QueueMenu);
    }

    private async Task AddDownloadAsync(string? initial = null)
    {
        if (_engine is not { } engine || _commands is not { } commands) return;
        await commands.Run("Add download", async () =>
        {
            var dialog = new AddDownloadDialog(_preferences, initial);
            if (await Show<AddSelection?>(dialog, this, _closing.Token) is not { } selection) return;
            string? folder = string.Equals(selection.Destination, _preferences.DefaultFolder,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? null : selection.Destination;
            var problems = new List<string>();
            Guid? duplicate = null;
            void Record(AddResult result, string url)
            {
                if (result.Status == AddStatus.Duplicate) duplicate ??= result.JobId;
                else if (!result.Ok) problems.Add(UrlPolicy.Redact(url) + "\n" + result.Message);
            }

            bool primaryAccepted = false;
            foreach (MediaDownloadChoice media in selection.Media)
            {
                if (media.IsSubtitle && !primaryAccepted) continue;
                AddResult result = engine.Add(new AddRequest(media.Url, folder, media.FileName, StartNow: !selection.QueueOnly,
                    Referer: media.Referer, UserAgent: media.UserAgent, Kind: media.Kind, OriginalPageUrl: media.OriginalPageUrl,
                    MediaProvider: media.Provider, MediaId: media.MediaId, MediaQuality: media.Quality, MediaThumbnailUrl: media.ThumbnailUrl,
                    MediaExpiresAt: media.ExpiresAt, MediaPlanJson: media.MediaPlanJson, MediaFormatId: media.FormatId, Output: media.Output,
                    MediaMetadataJson: media.MediaMetadataJson, Secrets: media.Secrets, HostCookies: media.HostCookies, OriginHeader: media.OriginHeader));
                if (!media.IsSubtitle) primaryAccepted = result.Ok;
                Record(result, media.Url);
            }
            foreach (Uri url in selection.Urls)
            {
                bool hls = url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
                Record(engine.Add(new AddRequest(url.AbsoluteUri, folder, StartNow: !selection.QueueOnly,
                    Kind: hls ? JobKind.Hls : JobKind.Http)), url.AbsoluteUri);
            }
            if (duplicate is Guid id && engine.Snapshot(id) is { } existing &&
                await Confirm(this, "Download already exists", $"{existing.FileName} is already in the list.", "Show download", _closing.Token))
                Reveal(id);
            if (problems.Count > 0) await Message(this, "Some links were not added", string.Join("\n\n", problems.Take(12)));
        });
    }

    private async Task OpenSettingsAsync()
    {
        if (_engine is not { } engine || _commands is not { } commands) return;
        var dialog = new SettingsDialog(_preferences, engine, ImportListAsync, ExportListAsync);
        if (await Show<VesperPreferences?>(dialog, this, _closing.Token) is not { } updated) return;
        bool restart = updated.AllowPrivateNetworks != _preferences.AllowPrivateNetworks ||
            updated.ProxyMode != _preferences.ProxyMode || updated.ProxyAddress != _preferences.ProxyAddress ||
            updated.EnableAdaptiveHttp2 != _preferences.EnableAdaptiveHttp2;
        CopyPreferences(updated, _preferences);
        if (SettingsStore.Save(_preferences) is { } error) Notify("Settings were not saved", error);
        EngineHost.Apply(engine, _preferences);
        ActivityChanged(engine.Snapshots().Any(IsTransferActive));
        ApplyAppearance();
        RefreshList();
        if (restart) await Message(this, "Settings", "Network access, proxy and HTTP protocol changes apply after restarting VESPER.");
    }

    private async Task ImportListAsync(Window owner)
    {
        if (_engine is not { } engine || await OpenFile(owner, "Import download list", "*.json", "*.csv") is not { } path) return;
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > DownloadListTransfer.MaxInputBytes)
                throw new IOException("The download list is too large.");
            using var reader = new StreamReader(input);
            char[] characters = new char[checked((int)input.Length + 1)];
            int length = await reader.ReadBlockAsync(characters);
            if (length == characters.Length) throw new IOException("The download list changed while it was being read.");
            var parsed = DownloadListTransfer.Read(new string(characters, 0, length), Path.GetExtension(path));
            if (!parsed.Success || parsed.Entries.Count == 0)
            { await Message(owner, "Import download list", parsed.Error ?? "The list contains no downloads."); return; }
            if (!await Confirm(owner, "Import download list", $"Import {parsed.Entries.Count} downloads? Queued items may start after import.", "Import")) return;

            int added = 0, duplicates = 0;
            var errors = new List<string>();
            var queued = new List<Guid>();
            foreach (DownloadListEntry entry in parsed.Entries)
            {
                try
                {
                    var result = engine.Add(new AddRequest(entry.Url, ImportSiteFolder(_preferences, entry),
                        StartNow: false, Kind: entry.Kind, InitiallyPaused: true));
                    if (result.Status == AddStatus.Added)
                    {
                        added++;
                        if (entry.State == DownloadListState.Queued) queued.Add(result.JobId);
                    }
                    else if (result.Status == AddStatus.Duplicate) duplicates++;
                    else errors.Add(result.Message);
                }
                catch (IOException ex) { errors.Add(ex.Message); break; }
            }
            if (errors.Count == 0)
                foreach (Guid id in queued)
                {
                    try { engine.Resume(id); }
                    catch (IOException ex) { errors.Add(ex.Message); break; }
                }
            await Message(owner, "Import download list", $"{added} added, {duplicates} already in the list." +
                (errors.Count > 0 ? "\n\n" + string.Join("\n", errors.Take(8)) : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { await Message(owner, "Import download list", ex.Message); }
    }

    internal static string? ImportSiteFolder(VesperPreferences preferences, DownloadListEntry entry) =>
        SiteRule.ForPage(preferences.SiteRules, entry.Url)?.Folder;

    private async Task ExportListAsync(Window owner)
    {
        if (_engine is not { } engine) return;
        var list = DownloadListTransfer.CreateExport(engine.Snapshots());
        if (list.Entries.Count == 0)
        { await Message(owner, "Export download list", "There are no transferable downloads."); return; }
        using var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export download list", SuggestedFileName = "vesper-download-list", DefaultExtension = "json",
            FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }, new FilePickerFileType("CSV") { Patterns = ["*.csv"] }],
            ShowOverwritePrompt = true
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        try
        {
            string contents = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".json" => DownloadListTransfer.WriteJson(list.Entries),
                ".csv" => DownloadListTransfer.WriteCsv(list.Entries),
                _ => throw new IOException("Use a .json or .csv filename.")
            };
            await File.WriteAllTextAsync(path, contents);
            await Message(owner, "Export download list", $"{list.Entries.Count} entries exported. {list.Skipped} entries could not be transferred.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { await Message(owner, "Export download list", ex.Message); }
    }
    internal static void CopyPreferences(VesperPreferences from, VesperPreferences to)
    {
        to.Theme = from.Theme; to.Density = from.Density; to.Motion = from.Motion; to.Botanical = from.Botanical;
        to.ShowMissingCompleted = from.ShowMissingCompleted; to.CategoryFolders = from.CategoryFolders; to.DefaultFolder = from.DefaultFolder;
        to.FileNameTemplate = from.FileNameTemplate;
        to.SiteRules = SiteRule.Normalize(from.SiteRules);
        to.ConcurrentTransfers = from.ConcurrentTransfers; to.GlobalRateLimitKbs = from.GlobalRateLimitKbs;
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
    }

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.Text) || e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetText() is { Length: > 0 } text)
        {
            await AddDownloadAsync(text);
            return;
        }
        string[] paths = e.DataTransfer.TryGetFiles()?.Select(file => file.TryGetLocalPath()).OfType<string>().Take(100).ToArray() ?? [];
        string[] urls = await Task.Run(() => paths.Select(ReadInternetShortcut).OfType<string>().ToArray());
        if (urls.Length > 0) await AddDownloadAsync(string.Join(Environment.NewLine, urls));
        else if (paths.Length > 0) Notify("Cannot add link", "Drop a web link or a .url internet shortcut.");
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

}
