using System.Diagnostics;
using Avalonia.Controls;
using Vesper.Engine;

namespace VESPER;

internal sealed class DownloadCommands(Window owner, DownloadEngine engine, VesperPreferences preferences)
{
    private static readonly HashSet<string> RunnableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msp", ".mst", ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".scr", ".com", ".lnk", ".hta", ".jar", ".reg", ".msix", ".appx", ".appinstaller",
        ".application", ".appref-ms", ".url", ".scf", ".cpl", ".chm", ".pif", ".xll", ".one", ".library-ms",
        ".search-ms", ".settingcontent-ms", ".iso", ".img", ".vhd", ".vhdx", ".desktop", ".sh", ".run", ".appimage"
    };

    internal static bool CanCancel(JobSnapshot snapshot) => snapshot.Kind != JobKind.BrowserFile &&
        snapshot.State is not (JobState.Completed or JobState.Verifying or JobState.Finalizing or JobState.Converting);

    internal async Task Run(string title, Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or System.ComponentModel.Win32Exception or Microsoft.Data.Sqlite.SqliteException)
        {
            if (owner.IsVisible) await Dialogs.Message(owner, title, ex.Message);
        }
    }

    internal Task Run(string title, Action operation) => Run(title, () => { operation(); return Task.CompletedTask; });

    internal async Task OpenAsync(JobSnapshot snapshot)
    {
        string? path = snapshot.FinalPath;
        if (snapshot.State != JobState.Completed || path is null)
        {
            await Dialogs.Message(owner, "Open file", "The completed file is unavailable. Use Locate file if it was moved.");
            return;
        }
        if (RequiresOpenConfirmation(path) && !await Dialogs.Confirm(owner, "Open file",
            $"{Path.GetFileName(path)} can run code, open a shortcut, or mount a disk image. Only open it if you trust the source.", "Open file")) return;
        OpenCompletedFileResult result = await engine.OpenCompletedFileAsync(snapshot.Id, path);
        using (result.Lease)
        {
            if (result.Lease is null) await Dialogs.Message(owner, "Open file", result.Message);
            else if (owner.IsVisible) DesktopPlatform.OpenPath(path);
        }
    }

    internal static bool RequiresOpenConfirmation(string path) =>
        RunnableExtensions.Contains(Path.GetExtension(path)) ||
        !OperatingSystem.IsWindows() && File.Exists(path) &&
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    internal void ShowFolder(JobSnapshot snapshot)
    {
        string? file = snapshot.State == JobState.Completed ? snapshot.FinalPath : snapshot.PartialPath;
        if (file is not null && PathSafety.Inspect(file).Exists && Path.GetDirectoryName(file) is { } parent)
            DesktopPlatform.ShowFolder(parent, file);
        else if (Directory.Exists(snapshot.Destination)) DesktopPlatform.ShowFolder(snapshot.Destination);
        else throw new IOException("The download folder is unavailable.");
    }

    internal async Task CancelAsync(IReadOnlyList<JobSnapshot> snapshots)
    {
        var jobs = snapshots.Select(item => engine.Snapshot(item.Id)).OfType<JobSnapshot>().Where(CanCancel).ToArray();
        if (jobs.Length == 0) return;
        decimal total = jobs.Sum(item => (decimal)Math.Max(0, item.CommittedBytes));
        long saved = (long)Math.Min(total, long.MaxValue);
        if (!await Dialogs.Confirm(owner, "Cancel download", $"Cancel {jobs.Length} download(s) and delete {Formatting.Bytes(saved)} of saved partial data?",
            "Cancel download")) return;
        var errors = new List<string>();
        foreach (JobSnapshot job in jobs)
        {
            try
            {
                var result = await engine.CancelDownloadAsync(job.Id);
                if (!result.Cancelled) errors.Add(job.FileName + " — " + result.Message);
            }
            catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
            { errors.Add(job.FileName + " — " + ex.Message); }
        }
        if (errors.Count > 0) await Dialogs.Message(owner, "Cancel download", string.Join("\n", errors));
    }

    internal async Task RemoveAsync(IReadOnlyList<JobSnapshot> snapshots)
    {
        if (snapshots.Count == 0 || !await Dialogs.Confirm(owner, "Remove from list",
            $"Remove {snapshots.Count} download(s) from the list? Files and saved partial data stay on disk.", "Remove")) return;
        var errors = new List<string>();
        foreach (JobSnapshot job in snapshots)
        {
            try
            {
                var result = engine.RemoveFromList(job.Id);
                if (!result.Removed) errors.Add(job.FileName + " — " + result.Message);
            }
            catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
            { errors.Add(job.FileName + " — " + ex.Message); }
        }
        if (errors.Count > 0) await Dialogs.Message(owner, "Remove from list", string.Join("\n", errors));
    }

    internal async Task DeleteAsync(JobSnapshot job)
    {
        if (!await Dialogs.Confirm(owner, "Delete downloaded file", $"Move this file to the system trash?\n\n{job.FinalPath}\n\nThe entry will also be removed.",
            "Move to trash")) return;
        var result = await engine.DeleteDownloadedFileAsync(job.Id, EngineHost.RecycleFile, job.FinalPath);
        if (!result.Deleted) await Dialogs.Message(owner, "Delete downloaded file", result.Message);
    }

    internal async Task RestartAsync(JobSnapshot job)
    {
        if (!await Dialogs.Confirm(owner, "Start over", $"Start {job.FileName} over and discard its saved partial data?", "Start over")) return;
        if (!engine.RestartFromScratch(job.Id)) await Dialogs.Message(owner, "Start over", "This download could not be restarted.");
    }

    internal async Task ApproveAsync(JobSnapshot job)
    {
        if (await Dialogs.Confirm(owner, "Resume unverified data", "The server could not prove this is the same file. A changed source may produce a damaged file.",
            "Resume anyway")) engine.ApproveUnverifiedResume(job.Id);
    }

    internal async Task LocateAsync(JobSnapshot job)
    {
        if (await Dialogs.OpenFile(owner, "Locate " + job.FileName) is not { } file) return;
        var result = await engine.LocateFileAsync(job.Id, file);
        if (!result.Deleted) await Dialogs.Message(owner, "Locate file", result.Message);
    }

    internal async Task VerifyAsync(JobSnapshot job)
    {
        var result = await engine.VerifyIntegrityAsync(job.Id);
        await Dialogs.Message(owner, "Verify integrity", result.Message);
    }

    internal async Task SetChecksumAsync(JobSnapshot job)
    {
        if (await Dialogs.Prompt(owner, "Expected checksum", "Enter the SHA-256 from a trusted source.", "", "Save") is { } checksum
            && !engine.SetExpectedSha256(job.Id, checksum.Trim()))
            await Dialogs.Message(owner, "Expected checksum", "Enter a valid SHA-256 checksum.");
    }

    internal async Task RenameAsync(JobSnapshot job)
    {
        if (await Dialogs.Prompt(owner, "Rename entry", job.State == JobState.Completed
            ? "Display name in VESPER" : "File name to use when the download finishes", job.FileName, "Save") is { Length: > 0 } name)
            engine.Rename(job.Id, name);
    }

    internal async Task LimitAsync(JobSnapshot job)
    {
        if (await Dialogs.Prompt(owner, "Transfer bandwidth", "Maximum KB/s. Enter 0 for unlimited.",
            (job.SpeedLimitBytes / 1000).ToString(), "Save") is not { } text) return;
        if (int.TryParse(text, out int kb) && kb is >= 0 and <= 10_000_000) engine.SetSpeedLimit(job.Id, kb * 1000L);
        else await Dialogs.Message(owner, "Transfer bandwidth", "Enter a number between 0 and 10,000,000 KB/s.");
    }

    internal Task RescueAsync(JobSnapshot job) => Dialogs.Show<object?>(new RescueDialog(engine, job), owner);

    internal async Task DetailsAsync(JobSnapshot initial)
    {
        var detail = new DownloadDetailsDialog(engine, preferences, engine.Snapshot(initial.Id) ?? initial);
        await Dialogs.Show<object?>(detail, owner);
    }

    internal async Task SetGlobalLimitAsync(long value)
    {
        preferences.GlobalRateLimitKbs = (int)value;
        EngineHost.Apply(engine, preferences);
        if (SettingsStore.Save(preferences) is { } error) await Dialogs.Message(owner, "Bandwidth", error);
    }
}

internal static class DownloadActionEligibility
{
    public static bool CanOpenFile(JobSnapshot job) =>
        job.Kind != JobKind.BrowserFile && job.State == JobState.Completed && !job.FileMissing;

    public static bool CanLocateFile(JobSnapshot job) =>
        job.Kind != JobKind.BrowserFile && job.State == JobState.Completed && job.FileMissing;

    public static bool CanShowFolder(JobSnapshot job) => job.State is JobState.Completed or JobState.Suspect;

    public static bool CanResume(JobSnapshot job)
    {
        if (job.IsCleanupPending || job.State is not
            (JobState.Paused or JobState.Failed or JobState.NeedsAttention or JobState.Cancelled)) return false;
        return !(job.State == JobState.NeedsAttention
            && job.Reason is ("no-validator" or "recovery-integrity-missing"));
    }

    public static bool CanReplaceOrRefresh(JobSnapshot job)
    {
        if (job.IsCleanupPending || job.State is not
            (JobState.Paused or JobState.NeedsLink or JobState.NeedsAttention or JobState.Failed or JobState.Queued or JobState.WaitingForRetry))
            return false;
        return job.Kind == JobKind.Http || IsRefreshOnly(job);
    }

    public static string ReplacementLabel(JobSnapshot job) =>
        IsRefreshOnly(job)
            ? "Refresh original media link"
            : "Replace link";

    public static bool IsRefreshOnly(JobSnapshot job) =>
        job.Kind != JobKind.Http && MediaSourceRescue.CanRefresh(job);

    public static bool CanStartOver(JobSnapshot job)
    {
        if (job.Kind is JobKind.BrowserFile or JobKind.BrowserStream) return false;
        if (job.IsCleanupPending) return job.State == JobState.NeedsAttention;
        return job.CommittedBytes > 0 && job.State is
            (JobState.NeedsAttention or JobState.Failed or JobState.Suspect or JobState.Paused or JobState.NeedsLink);
    }
}
