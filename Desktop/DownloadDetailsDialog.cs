using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using Vesper.Engine;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Models;

namespace VESPER;

internal sealed class DownloadDetailsDialog : VesperDialog
{
    private readonly DownloadEngine _engine;
    private readonly DownloadCommands _commands;
    private readonly CancellationTokenSource _posterLifetime = new();
    private readonly StackPanel _content = new() { Spacing = 0 };
    private readonly Dictionary<string, Control> _liveFields = [];
    private TextBlock _fileName = new();
    private TextBlock _fileType = new();
    private VesperGlyph _statusIcon = new();
    private TextBlock _statusText = new();
    private readonly ProgressBar _progress = new() { Height = 4, Minimum = 0, Maximum = 100, IsVisible = false };
    private Bitmap? _posterBitmap;
    private JobSnapshot _job;
    private string[] _fieldKeys = [];
    private bool _showDiagnostics;
    private bool _closed;
    private bool _runningAction;

    internal DownloadDetailsDialog(DownloadEngine engine, VesperPreferences preferences, JobSnapshot job)
        : base("Download details", 516, 393)
    {
        _engine = engine;
        _commands = new DownloadCommands(this, engine, preferences);
        _job = job;
        Height = double.NaN;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 620;
        Body.Margin = new Thickness(24, 16, 24, 17);
        Body.Children.Add(_content);
        Build();

        _engine.JobChanged += OnJobChanged;
        _engine.Progress += OnProgress;
        Opened += async (_, _) =>
        {
            Apply(_engine.Snapshot(_job.Id) ?? _job);
            await LoadPosterAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _engine.JobChanged -= OnJobChanged;
            _engine.Progress -= OnProgress;
            _posterLifetime.Cancel();
            _posterLifetime.Dispose();
            _posterBitmap?.Dispose();
        };
    }

    private void OnJobChanged(JobSnapshot snapshot)
    {
        if (snapshot.Id == _job.Id) Post(() => Apply(snapshot));
    }

    private void OnProgress(IReadOnlyList<JobSnapshot> snapshots)
    {
        JobSnapshot? snapshot = snapshots.FirstOrDefault(item => item.Id == _job.Id);
        if (snapshot is not null) Post(() => Apply(snapshot));
    }

    private void Post(Action action)
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed) action();
        });
    }

    private void Apply(JobSnapshot snapshot)
    {
        bool structural = snapshot.State != _job.State || snapshot.ShowTransferProgress != _job.ShowTransferProgress
            || snapshot.Message != _job.Message || snapshot.FileMissing != _job.FileMissing
            || snapshot.FileName != _job.FileName || snapshot.Reason != _job.Reason
            || snapshot.SourceUrl != _job.SourceUrl || snapshot.OriginalPageUrl != _job.OriginalPageUrl
            || snapshot.MediaProvider != _job.MediaProvider || snapshot.MediaQuality != _job.MediaQuality
            || snapshot.MediaExpiresAt != _job.MediaExpiresAt || snapshot.Kind != _job.Kind
            || snapshot.FinalPath != _job.FinalPath || snapshot.Destination != _job.Destination
            || snapshot.IsCleanupPending != _job.IsCleanupPending || snapshot.IsLiveRecording != _job.IsLiveRecording
            || snapshot.HasExpectedHash != _job.HasExpectedHash || snapshot.Sha256Verified != _job.Sha256Verified
            || snapshot.Rescue != _job.Rescue || snapshot.TotalBytes != _job.TotalBytes;
        _job = snapshot;

        if (structural || !SameFieldKeys()) Build();
        else UpdateLive();
    }

    private bool SameFieldKeys() => _fieldKeys.AsSpan().SequenceEqual(Fields().Select(field => field.Key).ToArray());

    private void UpdateLive()
    {
        (string status, Glyph glyph, _) = StatusLine();
        _statusText.Text = status;
        _statusIcon.Symbol = glyph;
        _progress.Value = Math.Clamp((_job.Fraction ?? 0) * 100, 0, 100);

        foreach ((string key, string value) in Fields())
        {
            if (!_liveFields.TryGetValue(key, out Control? control)) continue;
            string display = DisplayValue(key, value);
            if (control is Button button) button.Content = LinkContent(display);
            else if (control is TextBlock text) text.Text = display;
            ToolTip.SetTip(control, value);
        }
    }

    private void Build()
    {
        _content.Children.Clear();
        _liveFields.Clear();
        _fieldKeys = Fields().Select(field => field.Key).ToArray();

        double artworkWidth = _posterBitmap is null ? 49 : 116;
        var summary = new Grid
        {
            ColumnDefinitions = Columns(new GridLength(artworkWidth), new GridLength(1, GridUnitType.Star)),
            ColumnSpacing = 18,
            MinHeight = 84
        };
        var posterFrame = new Border
        {
            Width = artworkWidth, Height = _posterBitmap is null ? 49 : 66,
            CornerRadius = new CornerRadius(_posterBitmap is null ? 7 : 0), ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Top
        };
        posterFrame[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperSecondary");
        AutomationProperties.SetName(posterFrame, "Media thumbnail");
        if (_posterBitmap is null)
        {
            VesperGlyph placeholder = VesperGlyph.Create(VesperGlyph.ForFile(DownloadItem.From(_job).FileType), 24);
            placeholder.HorizontalAlignment = HorizontalAlignment.Center;
            placeholder.VerticalAlignment = VerticalAlignment.Center;
            posterFrame.Child = placeholder;
        }
        else posterFrame.Child = new Image { Source = _posterBitmap, Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
        Grid.SetColumn(posterFrame, 0);
        summary.Children.Add(posterFrame);

        _fileName = new TextBlock { FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        _fileType = new TextBlock { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        _statusText = new TextBlock { FontSize = 12, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center };
        var heading = new StackPanel { Spacing = 5, Margin = new Thickness(0, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        _fileName.Text = _job.FileName;
        _fileType.Text = FileTypeText();
        _fileType.Margin = new Thickness(0, 5, 0, 0);
        _fileType[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("VesperMuted");
        heading.Children.Add(_fileName);
        heading.Children.Add(_fileType);

        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        (string statusText, Glyph glyph, string tone) = StatusLine();
        _statusText.Text = statusText;
        _statusIcon = VesperGlyph.Create(glyph, 15, tone);
        _statusText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(tone);
        status.Children.Add(_statusIcon);
        status.Children.Add(_statusText);
        heading.Children.Add(status);
        Grid.SetColumn(heading, 1);
        summary.Children.Add(heading);
        _content.Children.Add(summary);

        if (_job.ShowTransferProgress && _job.Fraction is not null && _job.ProgressBytes > 0)
        {
            _progress.IsVisible = true;
            _progress.Value = Math.Clamp((_job.Fraction ?? 0) * 100, 0, 100);
            _progress[!ProgressBar.ForegroundProperty] = new DynamicResourceExtension(_job.State switch
            {
                JobState.Paused or JobState.NeedsLink or JobState.NeedsAttention or JobState.WaitingForRetry => "VesperProgressAmber",
                JobState.Failed or JobState.Suspect => "VesperProgressRed",
                _ => "VesperProgressGreen"
            });
            _progress[!ProgressBar.BackgroundProperty] = new DynamicResourceExtension("VesperProgressTrack");
            _progress.Margin = new Thickness(0, 7, 0, 2);
            _content.Children.Add(_progress);
        }
        else _progress.IsVisible = false;

        if (Explanation() is { Length: > 0 } explanation)
        {
            TextBlock note = Dialogs.Text(explanation, muted: true);
            note.FontSize = 11;
            note.Margin = new Thickness(0, 12, 0, 9);
            _content.Children.Add(note);
        }

        AddDivider(new Thickness(0, 8, 0, 9));
        foreach ((string key, string value) in Fields()) AddField(key, value);

        bool canVerify = DownloadActionEligibility.CanOpenFile(_job);
        if (_job.MediaExpiresAt is not null || canVerify || _showDiagnostics)
        {
            var details = new Button
            {
                Content = new TextBlock
                {
                    Text = _showDiagnostics ? "Hide technical details" : "Show technical details",
                    TextDecorations = TextDecorations.Underline
                },
                Classes = { "link" },
                HorizontalAlignment = HorizontalAlignment.Left
            };
            details.Click += (_, _) => { _showDiagnostics = !_showDiagnostics; Build(); };
            AutomationProperties.SetName(details, _showDiagnostics ? "Hide technical details" : "Show technical details");
            _content.Children.Add(details);
            if (_showDiagnostics && canVerify)
            {
                var verify = CreateActionButton("Verify integrity", false,
                    () => _commands.Run("Verify integrity", () => _commands.VerifyAsync(_job)));
                verify.HorizontalAlignment = HorizontalAlignment.Left;
                _content.Children.Add(verify);
            }
        }

        BuildFooter();
    }

    private void AddField(string key, string value)
    {
        var row = new Grid
        {
            ColumnDefinitions = Columns(new GridLength(24), new GridLength(119), new GridLength(1, GridUnitType.Star)),
            MinHeight = 31
        };
        VesperGlyph glyph = VesperGlyph.Create(FieldGlyph(key), 15, key switch
        {
            "Save to" or "Last known path" or "Partial file" => "VesperAmber",
            "Original page" or "Website" or "Source" or "Quality" => "VesperLink",
            _ => "VesperMutedGreen"
        });
        glyph.HorizontalAlignment = HorizontalAlignment.Left;
        glyph.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(glyph);

        var label = Dialogs.Text(key, muted: true);
        label.FontSize = 11;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(label, 1);
        row.Children.Add(label);

        Control field;
        if (key is "Original page" or "Website" && OriginalPageUri() is { } uri)
        {
            field = new Button
            {
                Content = LinkContent(DisplayValue(key, value)), Classes = { "link" },
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center
            };
            ToolTip.SetTip(field, value);
            ((Button)field).Click += async (_, _) => await _commands.Run("Open source", () => DesktopPlatform.OpenPath(uri.AbsoluteUri));
            AutomationProperties.SetName(field, $"Open original page on {uri.Host}");
        }
        else
        {
            var text = new TextBlock
            {
                Text = DisplayValue(key, value), FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap
            };
            field = text;
            ToolTip.SetTip(field, key == "Source" ? "Use Copy link for the complete URL." : value);
        }
        Grid.SetColumn(field, 2);
        row.Children.Add(field);
        _liveFields[key] = field;
        _content.Children.Add(row);
    }

    private void BuildFooter()
    {
        var grid = new Grid
        {
            ColumnDefinitions = Columns(new GridLength(1, GridUnitType.Star), GridLength.Auto),
            ColumnSpacing = 8
        };
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach ((string text, bool primary, Func<Task> action) in Actions())
            actions.Children.Add(CreateActionButton(text, primary, action));

        Grid.SetColumn(actions, 0);
        grid.Children.Add(actions);

        Button close = CancelButton("Close");
        close.MinWidth = 82;
        close.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(close, 1);
        grid.Children.Add(close);
        FooterHost.Content = grid;
    }

    private Button CreateActionButton(string text, bool primary, Func<Task> action)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = text switch { "Show in folder" => 121, "Start over…" => 104, _ => 92 },
            Margin = new Thickness(0, 0, 8, 0)
        };
        if (primary) button.Classes.Add("primary");
        button.Click += async (_, _) =>
        {
            if (_runningAction || _closed) return;
            _runningAction = true;
            SetActionButtonsEnabled(false);
            try { await action(); }
            finally
            {
                _runningAction = false;
                if (!_closed)
                {
                    SetActionButtonsEnabled(true);
                    Apply(_engine.Snapshot(_job.Id) ?? _job);
                }
            }
        };
        AutomationProperties.SetName(button, text.TrimEnd('…'));
        return button;
    }

    private void SetActionButtonsEnabled(bool enabled)
    {
        if (FooterHost.Content is not Grid grid) return;
        foreach (Button button in grid.GetVisualDescendants().OfType<Button>()) button.IsEnabled = enabled;
    }

    private IEnumerable<(string Text, bool Primary, Func<Task> Action)> Actions()
    {
        JobSnapshot job = _job;
        if (job.IsCleanupPending)
        {
            if (DownloadActionEligibility.CanStartOver(job))
                yield return ("Start over…", true, () => _commands.Run("Start over", () => _commands.RestartAsync(job)));
            yield return ("Cancel download", job.State == JobState.Cancelled,
                () => _commands.Run("Cancel download", () => _commands.CancelAsync([job])));
            yield break;
        }

        switch (job.State)
        {
            case JobState.Completed when job.FileMissing && DownloadActionEligibility.CanLocateFile(job):
                yield return ("Locate file", true, () => _commands.Run("Locate file", () => _commands.LocateAsync(job)));
                break;
            case JobState.Completed:
                if (DownloadActionEligibility.CanOpenFile(job))
                    yield return ("Open", true, () => _commands.Run("Open file", () => _commands.OpenAsync(job)));
                if (DownloadActionEligibility.CanShowFolder(job))
                    yield return ("Show in folder", !DownloadActionEligibility.CanOpenFile(job),
                        () => _commands.Run("Show folder", () => _commands.ShowFolder(job)));
                break;
            case JobState.Resolving or JobState.Downloading or JobState.WaitingForNetwork or JobState.WaitingForRetry or JobState.Converting:
                if (job.IsLiveRecording) yield return ("Stop and keep", true, () => _commands.Run("Stop and keep", () => _engine.StopAndKeepLive(job.Id)));
                yield return ("Pause", false, () => _commands.Run("Pause", () => _engine.Pause(job.Id)));
                if (DownloadActionEligibility.CanReplaceOrRefresh(job)) yield return ReplacementAction(job, false);
                break;
            case JobState.Paused:
                if (job.IsLiveRecording) yield return ("Stop and keep", true, () => _commands.Run("Stop and keep", () => _engine.StopAndKeepLive(job.Id)));
                if (DownloadActionEligibility.CanResume(job))
                    yield return ("Resume", !job.IsLiveRecording, () => _commands.Run("Resume", () => _engine.Resume(job.Id)));
                if (DownloadActionEligibility.CanReplaceOrRefresh(job)) yield return ReplacementAction(job, false);
                break;
            case JobState.Queued:
                if (job.IsLiveRecording) yield return ("Stop and keep", true, () => _commands.Run("Stop and keep", () => _engine.StopAndKeepLive(job.Id)));
                yield return ("Start now", !job.IsLiveRecording, () => _commands.Run("Start now", () => _engine.StartNow(job.Id)));
                if (DownloadActionEligibility.CanReplaceOrRefresh(job)) yield return ReplacementAction(job, false);
                break;
            case JobState.NeedsLink:
                if (DownloadActionEligibility.CanReplaceOrRefresh(job)) yield return ReplacementAction(job, true);
                if (job.IsLiveRecording) yield return ("Stop and keep", false, () => _commands.Run("Stop and keep", () => _engine.StopAndKeepLive(job.Id)));
                break;
            case JobState.Failed:
                if (DownloadActionEligibility.CanResume(job))
                    yield return ("Try again", true, () => _commands.Run("Try again", () => _engine.Resume(job.Id)));
                if (DownloadActionEligibility.CanReplaceOrRefresh(job)) yield return ReplacementAction(job, false);
                if (job.IsLiveRecording) yield return ("Stop and keep", false, () => _commands.Run("Stop and keep", () => _engine.StopAndKeepLive(job.Id)));
                break;
            case JobState.Suspect:
                yield return ("Show partial file", false, () => _commands.Run("Show partial file", () => _commands.ShowFolder(job)));
                if (DownloadActionEligibility.CanStartOver(job))
                    yield return ("Start over…", false, () => _commands.Run("Start over", () => _commands.RestartAsync(job)));
                break;
            case JobState.NeedsAttention:
                foreach (var action in AttentionActions(job)) yield return action;
                if (job.IsLiveRecording) yield return ("Stop and keep", false, () => _commands.Run("Stop and keep", () => _engine.StopAndKeepLive(job.Id)));
                break;
        }
    }

    private (string Text, bool Primary, Func<Task> Action) ReplacementAction(JobSnapshot job, bool primary) =>
        (DownloadActionEligibility.ReplacementLabel(job), primary,
            () => _commands.Run("Replace link", () => _commands.RescueAsync(job)));

    private IEnumerable<(string, bool, Func<Task>)> AttentionActions(JobSnapshot job)
    {
        switch (job.Reason)
        {
            case "no-validator":
                yield return ("Resume anyway…", true, () => _commands.Run("Resume without verification", () => _commands.ApproveAsync(job)));
                if (DownloadActionEligibility.CanReplaceOrRefresh(job)) yield return ReplacementAction(job, false);
                if (DownloadActionEligibility.CanStartOver(job))
                    yield return ("Start over…", false, () => _commands.Run("Start over", () => _commands.RestartAsync(job)));
                break;
            case "recovery-integrity-missing":
                if (DownloadActionEligibility.CanReplaceOrRefresh(job)) yield return ReplacementAction(job, true);
                if (DownloadActionEligibility.CanStartOver(job))
                    yield return ("Start over…", false, () => _commands.Run("Start over", () => _commands.RestartAsync(job)));
                break;
            case "changed" or "range-ignored" or "range-rejected" or "bad-range" or "piece-mismatch" or "html" or "auth" or "forbidden":
                if (DownloadActionEligibility.CanReplaceOrRefresh(job)) yield return ReplacementAction(job, true);
                if (DownloadActionEligibility.CanStartOver(job))
                    yield return ("Start over…", false, () => _commands.Run("Start over", () => _commands.RestartAsync(job)));
                break;
            default:
                if (DownloadActionEligibility.CanResume(job))
                    yield return ("Try again", true, () => _commands.Run("Try again", () => _engine.Resume(job.Id)));
                if (DownloadActionEligibility.CanReplaceOrRefresh(job))
                    yield return ReplacementAction(job, !DownloadActionEligibility.CanResume(job));
                if (DownloadActionEligibility.CanStartOver(job))
                    yield return ("Start over…", false, () => _commands.Run("Start over", () => _commands.RestartAsync(job)));
                break;
        }
    }

    private void AddDivider(Thickness margin)
    {
        var divider = new Border { Height = 1, Margin = margin };
        divider[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperDivider");
        _content.Children.Add(divider);
    }

    private string FileTypeText()
    {
        DownloadItem item = DownloadItem.From(_job);
        return item.Extension.Length == 0 ? item.FileType : $"{item.FileType} · {item.Extension}";
    }

    private (string Text, Glyph Symbol, string Brush) StatusLine()
    {
        int percent = _job.Fraction is double fraction ? (int)Math.Floor(fraction * 100) : 0;
        return _job.State switch
        {
            JobState.Completed when _job.FileMissing => ("Completed · file missing", Glyph.Warning, "VesperAmber"),
            JobState.Completed when _job.Reason == "live-gaps" => ("Completed with gaps", Glyph.Warning, "VesperAmber"),
            JobState.Completed => ("Completed", Glyph.Check, "VesperMutedGreen"),
            JobState.Downloading when _job.IsLiveRecording => (_job.Message.StartsWith("Recording live", StringComparison.Ordinal) ? _job.Message : "Recording live", Glyph.Download, "VesperMutedGreen"),
            JobState.Downloading when _job.FinishingTransfer => ("Finishing transfer", Glyph.Activity, "VesperMutedGreen"),
            JobState.Downloading => (_job.Fraction is null ? "Downloading" : $"Downloading ({percent}%)", Glyph.Download, "VesperMutedGreen"),
            JobState.Resolving => ("Contacting server", Glyph.Activity, "VesperMutedGreen"),
            JobState.Paused => ("Paused", Glyph.Pause, "VesperAmber"),
            JobState.Queued => ("Queued", Glyph.RemoveList, "VesperMuted"),
            JobState.WaitingForNetwork => ("Waiting for network", Glyph.Activity, "VesperMutedGreen"),
            JobState.WaitingForRetry => ("Waiting to retry", Glyph.Clock, "VesperAmber"),
            JobState.NeedsLink => ("Needs a new link", Glyph.Warning, "VesperRed"),
            JobState.NeedsAttention => ("Needs attention", Glyph.Warning, "VesperRed"),
            JobState.Verifying when _job.Reason == "prepare-media" => ("Preparing file", Glyph.Activity, "VesperMutedGreen"),
            JobState.Verifying => ("Checking", Glyph.Check, "VesperMutedGreen"),
            JobState.Finalizing => ("Preparing file", Glyph.Check, "VesperMutedGreen"),
            JobState.Converting => ("Converting", Glyph.Refresh, "VesperMutedGreen"),
            JobState.Suspect => ("Suspect integrity", Glyph.Warning, "VesperRed"),
            JobState.Failed => ("Failed", Glyph.Warning, "VesperRed"),
            _ => ("Cancelled", Glyph.Activity, "VesperMutedGreen")
        };
    }

    private string Explanation() => _job.State switch
    {
        JobState.Completed when _job.Kind == JobKind.BrowserFile => "Chrome saved this file. Open it from Chrome downloads.",
        JobState.Completed when _job.FileMissing => "The saved file is no longer at its recorded location. The download itself did not fail.",
        JobState.Completed when _job.Reason == "live-gaps" => "The recording was saved with missing live media. " + _job.Message,
        JobState.Completed when _job.Reason == "live-stopped" => _job.Message,
        JobState.NeedsAttention when _job.Reason == "recovery-integrity-missing" =>
            "Provide the original trusted piece checksums to resume. Saved data was kept. Open Replace link, then Advanced verification, to choose the map.",
        JobState.NeedsLink when _job.Kind == JobKind.BrowserStream && _job.OriginalPageUrl is { Length: > 0 } =>
            "Open the original page below and start a new media download. The saved fragments were kept.",
        JobState.NeedsLink when _job.Kind == JobKind.BrowserStream =>
            "This browser stream cannot use a replacement file link. The saved fragments were kept.",
        JobState.NeedsLink => $"The link no longer works. {(_job.CommittedBytes > 0 ? $"{Formatting.Bytes(_job.CommittedBytes)} is saved. " : "")}" +
            "VESPER checks that a replacement serves the same file before reusing any saved data.",
        JobState.Paused when _job.CommittedBytes > 0 => $"{Formatting.Bytes(_job.CommittedBytes)} is saved safely and will be reused.",
        JobState.Completed when _job.Reason == "saved-original" => _job.Message,
        JobState.Completed or JobState.Queued or JobState.Resolving => "",
        _ => _job.Message
    };

    private IEnumerable<(string Key, string Value)> Fields()
    {
        bool unfinished = _job.State != JobState.Completed;
        if (_job.TotalBytes is long total && unfinished && _job.ProgressBytes > 0)
        {
            string progress = _job.State == JobState.Downloading
                ? $"{Formatting.Bytes(_job.ProgressBytes)} of {Formatting.Bytes(total)}"
                : $"{Formatting.Bytes(_job.CommittedBytes)} saved of {Formatting.Bytes(total)}";
            yield return ("Progress", progress);
        }
        else if (unfinished && _job.CommittedBytes > 0)
            yield return ("Progress", $"{Formatting.Bytes(_job.CommittedBytes)} saved");

        if (_job.State == JobState.Downloading && _job.SpeedBytesPerSecond > 0)
            yield return ("Transfer", $"{Formatting.Rate(_job.SpeedBytesPerSecond)} · {_job.Connections} connection{(_job.Connections == 1 ? "" : "s")}");
        if (_job.Eta is { } eta) yield return ("Time left", Formatting.Eta(eta));
        if (_job.TotalBytes is null || !unfinished || _job.ProgressBytes == 0)
            yield return ("Size", _job.TotalBytes is long bytes ? Formatting.Bytes(bytes) : "Unknown");

        string path = _job.State == JobState.Completed ? _job.FinalPath ?? "" : Path.Combine(_job.Destination, _job.FileName);
        yield return (_job.State == JobState.Completed && _job.FileMissing ? "Last known path" : "Save to", PathSafety.ForDisplay(path));
        if (unfinished && _job.CommittedBytes > 0) yield return ("Partial file", PathSafety.ForDisplay(_job.PartialPath));
        if (_job.OriginalPageUrl is { Length: > 0 } original)
        {
            yield return (_job.Kind == JobKind.BrowserFile ? "Website" : "Original page", UrlPolicy.Redact(original));
            if (_job.MediaQuality is { Length: > 0 } quality) yield return ("Quality", MediaTransferBridge.DisplayQuality(quality));
            if (_showDiagnostics && _job.MediaExpiresAt is { } expiry) yield return ("Source link expires", expiry.ToLocalTime().ToString("g"));
        }
        else if (_job.SourceUrl.Length > 0) yield return ("Source", UrlPolicy.Redact(_job.SourceUrl));
        if (_job.Sha256Verified) yield return ("Integrity", "Matches the trusted SHA-256");
        else if (_job.HasExpectedHash && unfinished) yield return ("Integrity", "A trusted SHA-256 will be checked at the end");
        if (_job.Rescue is not (RescueMode.None or RescueMode.R4)) yield return ("Recovery", RescueText(_job.Rescue));
        if (_job.State is JobState.Downloading or JobState.Paused or JobState.Queued or JobState.WaitingForRetry)
            yield return ("Bandwidth", Formatting.RateLimit(_job.SpeedLimitBytes));
    }

    private string DisplayValue(string key, string value)
    {
        if (key is not ("Original page" or "Website") || OriginalPageUri() is not { } uri) return value;
        return _job.MediaProvider is { Length: > 0 } provider ? $"{provider} · {uri.Host}" : uri.Host;
    }

    private static TextBlock LinkContent(string text)
    {
        var content = new TextBlock
        {
            Text = text, TextDecorations = TextDecorations.Underline,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap
        };
        content[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("VesperLink");
        AutomationProperties.SetAccessibilityView(content, AccessibilityView.Raw);
        return content;
    }

    private Uri? OriginalPageUri()
    {
        if (_job.OriginalPageUrl is { } page && Uri.TryCreate(page, UriKind.Absolute, out Uri? uri)
            && uri.Scheme is "http" or "https") return uri;
        return null;
    }

    private static Glyph FieldGlyph(string key) => key switch
    {
        "Progress" => Glyph.Download,
        "Transfer" or "Bandwidth" => Glyph.Gauge,
        "Time left" or "Source link expires" => Glyph.Clock,
        "Source" or "Original page" or "Website" => Glyph.Link,
        "Save to" or "Last known path" or "Partial file" => Glyph.Folder,
        "Integrity" or "Recovery" => Glyph.Shield,
        "Size" => Glyph.Storage,
        "Quality" => Glyph.Quality,
        _ => Glyph.Info
    };

    private static string RescueText(RescueMode mode) => mode switch
    {
        RescueMode.R0 => "Same file confirmed by strong identity",
        RescueMode.R1 => "Continued from a new link; final checksum is mandatory",
        RescueMode.R1b => "Verified piece by piece against trusted checksums",
        _ => ""
    };

    private static ColumnDefinitions Columns(params GridLength[] widths)
    {
        var columns = new ColumnDefinitions();
        foreach (GridLength width in widths) columns.Add(new ColumnDefinition(width));
        return columns;
    }

    private async Task LoadPosterAsync()
    {
        if (_job.MediaThumbnailUrl is not { } address || !Uri.TryCreate(address, UriKind.Absolute, out Uri? uri)
            || uri.Scheme != Uri.UriSchemeHttps) return;

        try
        {
            using var http = new SecureHttpClient(EngineHost.MediaNetwork(maxConcurrent: 1));
            byte[]? bytes = await http.GetThumbnailAsync(uri, _posterLifetime.Token);
            if (bytes is null || _posterLifetime.IsCancellationRequested) return;
            Bitmap? bitmap = await Task.Run(() => DecodePoster(bytes, _posterLifetime.Token), _posterLifetime.Token);
            if (bitmap is null) return;
            if (_closed || _posterLifetime.IsCancellationRequested) { bitmap.Dispose(); return; }
            _posterBitmap?.Dispose();
            _posterBitmap = bitmap;
            Build();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or MediaResolverException
            or OperationCanceledException or HttpRequestException or ObjectDisposedException or OutOfMemoryException)
        { System.Diagnostics.Trace.WriteLine(ex.GetType().Name, "Media thumbnail"); }
    }

    private static Bitmap? DecodePoster(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null || (long)codec.Info.Width * codec.Info.Height > 4_000_000) return null;
        using var stream = new MemoryStream(bytes, writable: false);
        return Bitmap.DecodeToWidth(stream, Math.Min(420, codec.Info.Width));
    }
}
