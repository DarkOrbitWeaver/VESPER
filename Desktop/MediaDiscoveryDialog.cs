using Avalonia;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SkiaSharp;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Formats;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Utilities;
using static VESPER.Dialogs;

namespace VESPER;

internal sealed record MediaSelection(IReadOnlyList<MediaDownloadChoice> Jobs, bool QueueOnly);

internal sealed class MediaDiscoveryDialog : VesperDialog
{
    private readonly DefaultMediaResolver _resolver = new(EngineHost.MediaNetwork());
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Uri _url;
    private readonly BrowserDiscoveryMessage? _browser;
    private readonly TextBlock _title = new() { Text = "Checking link…", FontSize = 14, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _host = Text("", true);
    private readonly TextBlock _help = Text("", true);
    private readonly TextBlock _status = Text("", true);
    private readonly TextBlock _plan = Text("", true);
    private readonly Image _poster = new() { IsVisible = false, Stretch = Stretch.UniformToFill };
    private readonly StackPanel _formats = new() { Spacing = 4, IsVisible = false };
    private readonly StackPanel _collectionActions = new() { Spacing = 6, IsVisible = false };
    private readonly StackPanel _subtitles = new() { Spacing = 3 };
    private readonly StackPanel _entries = new() { Spacing = 3 };
    private readonly ComboBox _exact = new() { MinWidth = 240, IsVisible = false };
    private readonly ComboBox _output = new() { MinWidth = 154 };
    private readonly ComboBox _audio = new() { IsVisible = false };
    private readonly Button _subtitleOptions = new() { Content = "Subtitles: Off", Height = 26, MinHeight = 26 };
    private readonly MediaPresetRow[] _presets;
    private readonly Button _close;
    private int _quality;
    private readonly CheckBox _embed = new() { Content = "Embed compatible subtitles", IsVisible = false };
    private readonly CheckBox _trim = new() { Content = "Time range", Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBox _start = new() { Text = "00:00", Watermark = "Start", Width = 110 };
    private readonly TextBox _end = new() { Watermark = "End", Width = 110 };
    private readonly StackPanel _times;
    private readonly ClipRangeControl _clipRange = new() { IsVisible = false };
    private readonly Button _download;
    private readonly Button _queue;
    private readonly Button _related;
    private readonly Button _retry;
    private MediaItem? _item;
    private CollectionEntry[] _collection = [];
    private CheckBox[] _selection = [];
    private TextBlock[] _entryStatus = [];
    private CheckBox[] _subtitleChecks = [];
    private SubtitleTrack[] _subtitleTracks = [];
    private MediaRepresentation[] _available = [];
    private AudioTrack[] _audioTracks = [];
    private MediaOutputPreference[] _outputs = [];
    private bool _busy;
    private bool _closed;
    private bool _configuring;
    private Bitmap? _bitmap;

    internal MediaDiscoveryDialog(VesperPreferences preferences, Uri url, BrowserDiscoveryMessage? browser = null)
        : this(preferences, url, browser, null) { }

    internal MediaDiscoveryDialog(VesperPreferences preferences, IReadOnlyList<Uri> urls)
        : this(preferences, urls[0], null, urls) { }

    private MediaDiscoveryDialog(VesperPreferences preferences, Uri url, BrowserDiscoveryMessage? browser, IReadOnlyList<Uri>? urls)
        : base("Discover media", 650, 366, Glyph.Video, "VESPER  /  Discover media")
    {
        _url = url;
        _browser = browser;
        Body.Margin = new Thickness(24, 16, 24, 14);
        Body.Spacing = 12;
        Body.Children.Add(Heading("Find media"));
        _host.Text = url.Host;
        _host.FontSize = 11.5;
        _status.FontSize = _help.FontSize = 11.5;
        _help.Margin = new Thickness(2, 35, 0, 0);
        _help.IsVisible = false;

        var thumbnail = new Grid();
        VesperGlyph video = VesperGlyph.Create(Glyph.Video, 23);
        video.HorizontalAlignment = HorizontalAlignment.Center;
        video.VerticalAlignment = VerticalAlignment.Center;
        thumbnail.Children.Add(video);
        thumbnail.Children.Add(_poster);
        var frame = new Border { Height = 74, CornerRadius = new CornerRadius(5), ClipToBounds = true, Child = thumbnail };
        frame[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperSecondary");
        var source = new Grid { ColumnDefinitions = new ColumnDefinitions("132,*"), ColumnSpacing = 20, Margin = new Thickness(0, 3, 0, 0) };
        source.Children.Add(frame);
        var open = Button("View original", () => DesktopPlatform.OpenPath(_url.AbsoluteUri));
        open.Classes.Add("link");
        open.HorizontalAlignment = HorizontalAlignment.Left;
        open.Content = Row(VesperGlyph.Create(Glyph.Link, 17, "VesperLink"), Text("View original"));
        var summary = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        summary.Children.Add(_title);
        summary.Children.Add(_host);
        summary.Children.Add(open);
        Grid.SetColumn(summary, 1);
        source.Children.Add(summary);
        Body.Children.Add(source);
        _status.Margin = new Thickness(2, 5, 0, 0);
        Body.Children.Add(_status);
        Body.Children.Add(_help);

        _retry = AsyncButton("Check again", () => DiscoverAsync(_url, false));
        _retry.Content = Row(VesperGlyph.Create(Glyph.Refresh, 16), Text("Check again"));
        _related = AsyncButton("Show playlist", async () =>
        {
            if (_item?.Related is { } related) await DiscoverAsync(related.Url, true);
        });
        _related.IsVisible = false;
        Body.Children.Add(_related);
        Body.Children.Add(_formats);
        AutomationProperties.SetName(_audio, "Audio track");
        AutomationProperties.SetName(_output, "File format");
        AutomationProperties.SetName(_exact, "Specific media format");
        var subtitleTracks = new StackPanel { Spacing = 7, MinWidth = 215 };
        subtitleTracks.Children.Add(_subtitles);
        subtitleTracks.Children.Add(_embed);
        var subtitleList = new ScrollViewer { Content = subtitleTracks, MaxHeight = 280 };
        _subtitleOptions.Flyout = new Flyout { Content = subtitleList };
        var outputOptions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,154"), ColumnSpacing = 10 };
        outputOptions.Children.Add(_audio);
        Grid.SetColumn(_subtitleOptions, 1);
        outputOptions.Children.Add(_subtitleOptions);
        Grid.SetColumn(_output, 2);
        outputOptions.Children.Add(_output);
        _formats.Children.Add(outputOptions);
        _presets = [CreatePreset(0, "Best quality", Glyph.Crown, "VesperAmber"),
            CreatePreset(1, "Balanced", Glyph.Quality, "VesperLink"),
            CreatePreset(2, "Smallest", Glyph.Leaf, "VesperMutedGreen"),
            CreatePreset(3, "Audio only", Glyph.Audio, "VesperAudio"),
            CreatePreset(4, "More formats…", Glyph.Layers, "VesperMutedGreen")];
        var presets = new StackPanel();
        for (int index = 0; index < _presets.Length; index++)
        {
            if (index is > 1 and < 5)
            {
                var separator = new Border { Height = 1, Margin = new Thickness(11, 0) };
                separator[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperDivider");
                presets.Children.Add(separator);
            }
            presets.Children.Add(_presets[index].Button);
        }
        _formats.Children.Add(presets);
        _formats.Children.Add(_exact);
        _formats.Children.Add(_trim);
        _times = Row(Text("Start"), _start, Text("End"), _end);
        _times.IsVisible = false;
        _formats.Children.Add(_times);
        AutomationProperties.SetName(_clipRange, "Media trim range");
        _clipRange.RangeChanged += (_, _) => ClipRangeChanged();
        _formats.Children.Add(_clipRange);
        _formats.Children.Add(_plan);
        _collectionActions.Children.Add(Row(
            Button("Select all", () => SetCollectionSelection(true)),
            Button("Select none", () => SetCollectionSelection(false))));
        Body.Children.Add(_collectionActions);
        Body.Children.Add(_entries);
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        _close = CancelButton("Close");
        _close.MinWidth = 86;
        footer.Children.Add(_close);
        Footer.Children.Add(_retry);
        Footer.Children.Add(_queue = Button("Add to queue", () => _ = SubmitAsync(true)));
        _queue.Content = Row(VesperGlyph.Create(Glyph.QueueAdd, 17), Text("Add to queue"));
        AutomationProperties.SetName(_queue, "Add to queue");
        Footer.Children.Add(_download = Button("Download", () => _ = SubmitAsync(false), true));
        _download.Content = Row(VesperGlyph.Create(Glyph.Download, 17, "VesperActionInk"), Text("Download"));
        _download.MinWidth = 126;
        AutomationProperties.SetName(_download, "Download");
        FooterHost.Margin = new Thickness(24, 13, 24, 14);
        FooterHost.Content = null;
        Grid.SetColumn(Footer, 2);
        footer.Children.Add(Footer);
        FooterHost.Content = footer;

        foreach (var combo in new[] { _exact, _output, _audio })
            combo.SelectionChanged += (_, _) =>
            {
                if (!_configuring) ClearEntryAvailability();
                UpdateChoice(refreshPresets: true);
            };
        _trim.IsCheckedChanged += (_, _) => UpdateChoice();
        _embed.IsCheckedChanged += (_, _) => UpdateChoice(refreshPresets: true);
        _start.TextChanged += (_, _) => ClipTextChanged();
        _end.TextChanged += (_, _) => ClipTextChanged();
        _quality = SiteRule.ForPage(preferences.SiteRules, url.AbsoluteUri)?.AlwaysAudio == true ? 3 : 0;
        Opened += async (_, _) =>
        {
            if (urls is null) await DiscoverAsync(url, false);
            else ShowCollection("Multiple media links", urls.Take(200).Select((uri, index) => new CollectionEntry
                { Url = uri, MediaId = index.ToString(), Title = uri.Host + uri.AbsolutePath, Index = index }).ToArray(), urls.Count > 200);
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _lifetime.Cancel();
            _resolver.Dispose();
            _lifetime.Dispose();
            _poster.Source = null;
            _bitmap?.Dispose();
        };
        UpdateChoice(refreshPresets: true);
    }

    private async Task DiscoverAsync(Uri url, bool collection)
    {
        if (_busy || _closed) return;
        _busy = true;
        _status.Text = "Checking available media…";
        _help.IsVisible = false;
        UpdateChoice();
        try
        {
            CancellationToken ct = _lifetime.Token;
            var progress = new Progress<DiscoveryProgress>(update =>
            {
                if (_closed || !_busy) return;
                if (!string.IsNullOrWhiteSpace(update.Title)) _title.Text = update.Title;
                if (update.RepresentationCount > 0)
                    _status.Text = $"Checking {update.RepresentationCount} source representations…";
            });
            MediaDiscoveryResult result = await Task.Run(() => _resolver.ResolveAsync(new MediaDiscoveryRequest
            {
                Url = url,
                Browser = collection ? null : _browser,
                Progress = progress,
                Options = new DiscoveryOptions
                {
                    CollectionIntent = collection ? CollectionIntent.CollectionOnly : CollectionIntent.ItemOnly,
                    MaxCollectionItems = 200
                }
            }, ct), ct);
            if (_closed) return;
            if (result.Item is { } item) ShowItem(item);
            else if (result.Collection is { } list)
                ShowCollection(list.Title, list.Entries.Take(200).ToArray(), !list.IsComplete || list.Entries.Count > 200);
            else ShowFailure(result.Error?.UserMessage ?? "No downloadable media was found.",
                result.Error?.BrowserMayHelp == true, collection);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_closed)
                ShowFailure("The media source could not be checked. Check the connection and try again.", false, collection);
            System.Diagnostics.Trace.WriteLine(ex.Message, "Media discovery");
        }
        finally { _busy = false; if (!_closed) UpdateChoice(); }
    }

    private void ShowFailure(string message, bool browserMayHelp, bool collection)
    {
        if (!collection)
        {
            _item = null;
            _collection = [];
            _selection = [];
            _entryStatus = [];
            _entries.Children.Clear();
            _collectionActions.IsVisible = _related.IsVisible = _formats.IsVisible = _poster.IsVisible = false;
            _title.Text = "Could not check this page";
            _host.Text = _url.Host;
            Height = 366;
        }
        _status.Text = message;
        _help.Text = "Open the page in your browser and check the VESPER picker while the media is playing.";
        _help.IsVisible = browserMayHelp;
    }

    private void ShowItem(MediaItem item)
    {
        _configuring = true;
        _item = item;
        _collection = [];
        _collectionActions.IsVisible = false;
        _entries.Children.Clear();
        _entryStatus = [];
        _formats.IsVisible = true;
        _poster.IsVisible = false;
        Height = 610;
        _title.Text = string.IsNullOrWhiteSpace(item.Title) ? "Media source" : item.Title;
        _related.IsVisible = item.Related is not null;
        MediaItem playable = MediaTransferBridge.PlayableOnly(item);
        _available = playable.Representations
            .Where(rep => MediaTransferBridge.Prepare(playable, FormatPreferences.BestQuality, rep).Choice is not null)
            .OrderByDescending(rep => rep.Height ?? 0)
            .ThenByDescending(rep => rep.FrameRate ?? 0)
            .ThenByDescending(rep => rep.BitrateKbps ?? 0)
            .ThenBy(rep => rep.Id, StringComparer.Ordinal)
            .ToArray();
        if (_available.Length == 0)
        {
            _item = null;
            _formats.IsVisible = false;
            _related.IsVisible = false;
            Height = 366;
            _status.Text = item.Representations.Count > 0
                ? "Media found, but none of its formats are ready to download."
                : "This page did not provide a downloadable stream.";
            _configuring = false;
            return;
        }
        _host.Text = item.Provider + (item.IsLive ? "  ·  Live" :
            item.Duration is { } duration ? "  ·  " + ClipSelection.TimeText(duration) : "");
        _status.Text = $"{_available.Length} format{(_available.Length == 1 ? "" : "s")} available.";
        _exact.ItemsSource = _available.Select(rep => MediaTransferBridge.Prepare(item, FormatPreferences.BestQuality, rep)
            .Choice?.DisplayDetail ?? rep.Id).ToArray();
        _exact.SelectedIndex = _available.Length > 0 ? 0 : -1;
        _audioTracks = item.AudioTracks.ToArray();
        _audio.ItemsSource = new[] { "Automatic" }.Concat(_audioTracks.Select(track => track.Name ?? track.Language ?? track.Id)).ToArray();
        _audio.SelectedIndex = 0;
        _audio.IsVisible = true;
        _audio.IsEnabled = _audioTracks.Length > 0;
        _subtitleTracks = MediaTransferBridge.SelectableSubtitleTracks(item.Subtitles);
        _subtitleOptions.IsEnabled = _subtitleTracks.Length > 0;
        _subtitles.Children.Clear();
        _subtitleChecks = _subtitleTracks.Select(track =>
        {
            var check = new CheckBox { Content = (track.Name ?? track.Language) + (track.IsAutoGenerated ? " (automatic)" : "") };
            check.IsCheckedChanged += (_, _) => UpdateChoice(refreshPresets: true);
            _subtitles.Children.Add(check);
            return check;
        }).ToArray();
        _embed.IsChecked = _trim.IsChecked = false;
        _start.Text = "00:00";
        _end.Text = item.Duration is { } length ? ClipSelection.TimeText(length) : "";
        double clipLength = item.Duration is { TotalSeconds: > 0 and <= ClipSelection.LongestSeconds } known
            ? known.TotalSeconds : 0;
        _clipRange.SetDuration(clipLength);
        _clipRange.SetRange(0, clipLength);
        if (item.Thumbnail is { Scheme: "https" } thumbnail) _ = LoadThumbnailAsync(thumbnail);
        _configuring = false;
        UpdateChoice(refreshPresets: true);
    }

    private void ShowCollection(string title, CollectionEntry[] entries, bool truncated)
    {
        _configuring = true;
        _item = null;
        _collection = entries;
        _poster.IsVisible = false;
        Height = entries.Length > 0 ? 630 : 366;
        _title.Text = string.IsNullOrWhiteSpace(title) ? "Media collection" : title;
        _host.Text = _url.Host;
        _status.Text = truncated ? "Choose from the first 200 available entries." : "Choose the entries to prepare.";
        _related.IsVisible = false;
        _collectionActions.IsVisible = entries.Length > 0;
        _entries.Children.Clear();
        _subtitles.Children.Clear();
        _subtitleChecks = [];
        _subtitleTracks = [];
        _subtitleOptions.IsEnabled = false;
        _audio.IsVisible = _embed.IsVisible = false;
        _trim.IsChecked = false;
        _formats.IsVisible = entries.Length > 0;
        if (_quality == 4) _quality = 0;
        var rowStatuses = new List<TextBlock>(entries.Length);
        _selection = entries.Select(entry =>
        {
            var check = new CheckBox { Content = entry.Title ?? entry.MediaId };
            check.IsCheckedChanged += (_, _) => UpdateChoice();
            var row = new StackPanel { Spacing = 3 };
            row.Children.Add(check);
            var availability = Text("Not checked yet", true);
            rowStatuses.Add(availability);
            row.Children.Add(availability);
            _entries.Children.Add(row);
            return check;
        }).ToArray();
        _entryStatus = rowStatuses.ToArray();
        _configuring = false;
        UpdateChoice(refreshPresets: true);
    }

    private FormatPreferences Preferences(int quality)
    {
        FormatPreferences preferences = quality switch
        {
            1 => FormatPreferences.BalancedQuality, 2 => FormatPreferences.SmallestSuitable,
            3 => FormatPreferences.AudioOnly, _ => FormatPreferences.BestQuality
        };
        var subtitles = _subtitleChecks.Select((check, index) => (check, index)).Where(row => row.check.IsChecked == true)
            .Select(row => _subtitleTracks[row.index]).ToArray();
        return preferences with
        {
            AudioTrackId = _audio.IsVisible && _audio.SelectedIndex > 0 ? _audioTracks[_audio.SelectedIndex - 1].Id : null,
            SubtitleLanguages = subtitles.Select(track => TextUtil.NormalizeLang(track.Language)).Where(language => language.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            IncludeAutoSubtitles = subtitles.Any(track => track.IsAutoGenerated),
            EmbedSubtitles = _embed.IsChecked == true && _embed.IsVisible
        };
    }

    private void UpdateChoice(bool refreshPresets = false)
    {
        if (_configuring || _closed) return;
        _configuring = true;
        try
        {
            bool exact = _quality == 4;
            bool audio = _quality == 3 || _item is { } item && item.Representations.All(rep => !rep.HasVideo);
            _exact.IsVisible = exact && _item is not null;
            _output.IsEnabled = !exact && !_busy;
            _exact.IsEnabled = !_busy;
            _audio.IsEnabled = !_busy && _audioTracks.Length > 0;
            foreach (MediaPresetRow row in _presets) row.Button.IsEnabled = !_busy;
            var selectedSubtitles = _subtitleChecks.Select((check, index) => (check, index))
                .Where(row => row.check.IsChecked == true)
                .Select(row => _subtitleTracks[row.index]).ToArray();
            bool canEmbedSubtitles = selectedSubtitles.Any(MediaTransferBridge.IsEmbeddableSubtitle);
            if (!canEmbedSubtitles) _embed.IsChecked = false;
            _embed.IsVisible = canEmbedSubtitles;
            MediaOutputPreference[] choices = audio
                ? [MediaOutputPreference.M4a, MediaOutputPreference.Original, MediaOutputPreference.Opus, MediaOutputPreference.Wav, MediaOutputPreference.Mp3]
                : [MediaOutputPreference.CompatibleVideo, MediaOutputPreference.Original];
            if (!_outputs.AsSpan().SequenceEqual(choices))
            {
                _outputs = choices;
                _output.ItemsSource = audio
                    ? new[] { "M4A (compatible)", "Original audio", "Opus", "WAV", "MP3" }
                    : new[] { "MP4 (compatible)", "Original format" };
                _output.SelectedIndex = 0;
            }
            _subtitleOptions.Content = selectedSubtitles.Length == 0 ? "Subtitles: Off" : $"Subtitles: {selectedSubtitles.Length}";
            _subtitleOptions.IsEnabled = !_busy && _subtitleTracks.Length > 0;
            _retry.IsVisible = !_formats.IsVisible;
            _retry.IsEnabled = !_busy;
            _close.Content = _formats.IsVisible ? "Cancel" : "Close";
            if (refreshPresets) UpdatePresets(audio, exact);
            _related.IsEnabled = !_busy;
            var full = !_busy && _item is { } single ? Prepare(single, false) : default;
            string? unavailable = _item is { } media && full.Choice is { } format
                ? ClipSelection.UnavailableReason(media.IsLive, media.Duration, ClipSelection.ModeFor(format)) : null;
            _trim.IsEnabled = !_busy && full.Choice is not null && unavailable is null;
            if (!_trim.IsEnabled && !_busy) _trim.IsChecked = false;
            bool range = _trim.IsChecked == true;
            _trim.IsVisible = _item is not null;
            _times.IsVisible = _trim.IsVisible && range;
            _clipRange.IsVisible = _trim.IsVisible && range && _clipRange.EndSeconds > 0;
            _clipRange.IsEnabled = !_busy;
            var current = range && _item is { } target && full.Choice is not null ? Prepare(target, true) : full;
            if (_item is null && _collection.Length > 0)
            {
                int selectedCount = _selection.Count(check => check.IsChecked == true);
                _plan.Text = $"{selectedCount} selected  ·  {QualityName(_quality)}  ·  {_output.SelectedItem ?? "MP4 (compatible)"}. Each item is matched independently.";
            }
            else
            {
                _plan.Text = current.Error ?? unavailable ?? current.Choice?.SubtitleNotice ?? "";
            }
            bool allowed = !_busy && (current.Choice is not null || _collection.Length > 0 && !exact && _selection.Any(check => check.IsChecked == true));
            _download.IsVisible = _queue.IsVisible = _formats.IsVisible;
            _download.IsEnabled = _queue.IsEnabled = allowed;
        }
        finally { _configuring = false; }
    }

    private MediaPresetRow CreatePreset(int quality, string label, Glyph symbol, string ink)
    {
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("18,111,*,Auto,20"), ColumnSpacing = 9 };
        VesperGlyph icon = VesperGlyph.Create(symbol, 17, ink);
        icon.VerticalAlignment = VerticalAlignment.Center;
        content.Children.Add(icon);
        var name = new TextBlock { Text = label, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(name, 1);
        content.Children.Add(name);

        TextBlock details = Text("", true);
        details.FontSize = 11.5;
        details.TextWrapping = TextWrapping.NoWrap;
        details.TextTrimming = TextTrimming.CharacterEllipsis;
        details.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(details, 2);
        content.Children.Add(details);

        var container = new TextBlock { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center };
        container[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(ink);
        var badge = new Border
        {
            Child = container, Padding = new Thickness(7, 2), MinWidth = 40, CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center, IsVisible = false
        };
        badge[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperSecondary");
        Grid.SetColumn(badge, 3);
        content.Children.Add(badge);

        VesperGlyph marker = VesperGlyph.Create(Glyph.None, 16);
        marker.HorizontalAlignment = HorizontalAlignment.Center;
        marker.VerticalAlignment = VerticalAlignment.Center;
        var indicator = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Child = marker, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(indicator, 4);
        content.Children.Add(indicator);

        Button button = Button(label, () =>
        {
            _quality = quality;
            ClearEntryAvailability();
            UpdateChoice(refreshPresets: true);
            if (quality == 4 && _exact.IsVisible) _exact.IsDropDownOpen = true;
        });
        button.Content = content;
        button.Classes.Add("quiet");
        button.Classes.Add("format-choice");
        AutomationProperties.SetName(button, label);
        return new MediaPresetRow(button, details, badge, container, indicator, marker);
    }

    private void UpdatePresets(bool currentAudio, bool exact)
    {
        for (int index = 0; index < _presets.Length; index++)
        {
            MediaPresetRow row = _presets[index];
            bool chosen = index == _quality;
            row.Button.Classes.Set("current", chosen);
            AutomationProperties.SetItemStatus(row.Button, chosen ? "Selected" : "");
            row.Button.IsVisible = index < 4 || _item is not null;
            if (chosen && index < 4) row.Indicator[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperGreen");
            else row.Indicator.Background = Brushes.Transparent;
            row.Marker.Symbol = index == 4 ? Glyph.ChevronDown : chosen ? Glyph.Check : Glyph.Circle;
            row.Marker[!VesperGlyph.InkProperty] = new DynamicResourceExtension(chosen && index < 4 ? "VesperActionInk" : "VesperBorder");
            if (index == 4 || _item is not { } media)
            {
                row.Details.Text = "";
                row.Badge.IsVisible = false;
                continue;
            }

            bool audio = index == 3 || media.Representations.All(rep => !rep.HasVideo);
            MediaOutputPreference output = audio == currentAudio && !exact ? Output()
                : audio ? MediaOutputPreference.M4a : MediaOutputPreference.CompatibleVideo;
            var preview = MediaTransferBridge.Prepare(media, Preferences(index), output: output);
            row.Details.Text = preview.Choice?.DisplayDetail ?? "Unavailable";
            row.Container.Text = preview.Choice?.DisplayContainer ?? "";
            row.Badge.IsVisible = row.Container.Text.Length > 0;
        }
    }

    private sealed record MediaPresetRow(Button Button, TextBlock Details, Border Badge, TextBlock Container,
        Border Indicator, VesperGlyph Marker);

    private MediaOutputPreference Output() => _quality == 4 || _output.SelectedIndex < 0
        ? MediaOutputPreference.Original : _outputs[_output.SelectedIndex];

    private static string QualityName(int index) => index switch
    {
        1 => "Balanced", 2 => "Smallest suitable", 3 => "Audio only", _ => "Best quality"
    };

    private void SetCollectionSelection(bool selected)
    {
        foreach (CheckBox check in _selection) check.IsChecked = selected;
    }

    private void ClearEntryAvailability()
    {
        foreach (TextBlock status in _entryStatus) status.Text = "Not checked yet";
    }

    private void ClipTextChanged()
    {
        if (_item is { } item && ClipSelection.TryGetRange(_start.Text, _end.Text, item.Duration,
            out double start, out double end, out _))
            _clipRange.SetRange(start, end);
        UpdateChoice();
    }

    private void ClipRangeChanged()
    {
        if (_configuring || _closed) return;
        _configuring = true;
        try
        {
            _start.Text = ClipSelection.TimeText(_clipRange.StartSeconds);
            _end.Text = ClipSelection.TimeText(_clipRange.EndSeconds);
        }
        finally { _configuring = false; }
        UpdateChoice();
    }

    private (MediaDownloadChoice? Choice, string? Error) Prepare(MediaItem item, bool trim)
    {
        var preferences = Preferences(_quality);
        var exact = _exact.IsVisible && _exact.SelectedIndex >= 0 ? _available[_exact.SelectedIndex] : null;
        if (_exact.IsVisible && exact is null) return (null, "Choose an available source.");
        var full = MediaTransferBridge.Prepare(item, preferences, exact, Output());
        if (!trim || full.Choice is null) return full;
        var mode = ClipSelection.ModeFor(full.Choice);
        if (ClipSelection.UnavailableReason(item.IsLive, item.Duration, mode) is { } unavailable) return (null, unavailable);
        if (!ClipSelection.TryGetRange(_start.Text, _end.Text, item.Duration, out double start, out double end, out string error))
            return (null, error);
        return MediaTransferBridge.Prepare(item, preferences, exact, Output(), start, end);
    }

    private async Task SubmitAsync(bool queue)
    {
        if (_busy || _closed) return;
        _busy = true;
        UpdateChoice();
        try
        {
            var jobs = new List<MediaDownloadChoice>();
            if (_item is { } item)
            {
                var result = Prepare(item, _trim.IsChecked == true);
                if (result.Choice is null) { _status.Text = result.Error; return; }
                jobs.Add(result.Choice);
            }
            else
            {
                int[] selectedIndices = Enumerable.Range(0, _collection.Length)
                    .Where(index => _selection[index].IsChecked == true).ToArray();
                var entries = selectedIndices.Select(index => _collection[index]).ToArray();
                var preferences = Preferences(_quality);
                var output = Output();
                var results = new (MediaDownloadChoice? Choice, string? Error)[entries.Length];
                _status.Text = $"Preparing {entries.Length} selected entries…";
                await Parallel.ForEachAsync(Enumerable.Range(0, entries.Length), new ParallelOptions
                {
                    MaxDegreeOfParallelism = entries.Any(entry => entry.Url.Host.Contains("youtube", StringComparison.OrdinalIgnoreCase)) ? 1 : 4,
                    CancellationToken = _lifetime.Token
                }, async (index, token) =>
                {
                    CollectionEntry entry = entries[index];
                    var discovery = entry.Resolved is { } ready ? MediaDiscoveryResult.FromItem(ready) :
                        await _resolver.ResolveAsync(new MediaDiscoveryRequest { Url = entry.Url }, token).ConfigureAwait(false);
                    results[index] = discovery.Item is { } resolved
                        ? MediaTransferBridge.Prepare(resolved, preferences, output: output)
                        : (null, discovery.Error?.UserMessage ?? "Unavailable");
                });
                if (_closed) return;
                jobs.AddRange(results.Select(row => row.Choice).OfType<MediaDownloadChoice>());
                var errors = results.Select((row, index) => (row, index)).Where(x => x.row.Choice is null)
                    .Select(x => (entries[x.index].Title ?? entries[x.index].MediaId) + " — " + x.row.Error).ToArray();
                for (int i = 0; i < results.Length; i++)
                {
                    int entryIndex = selectedIndices[i];
                    if (entryIndex < _entryStatus.Length)
                        _entryStatus[entryIndex].Text = results[i].Choice is { } ready
                            ? $"Ready · {ready.DisplayContainer} · {ready.DisplayDetail}"
                            : "Skipped · " + (results[i].Error ?? "Unavailable");
                }
                if (jobs.Count == 0) { _status.Text = string.Join("\n", errors.Take(6)); return; }
                if (errors.Length > 0 && !await Confirm(this, "Partial media selection",
                    $"{jobs.Count} ready, {errors.Length} unavailable.\n\n" + string.Join("\n", errors.Take(6)), "Add ready items", _lifetime.Token))
                    return;
            }
            if (queue && jobs.Any(job => job.ExpiresAt is { } expiry && expiry < DateTimeOffset.UtcNow.AddHours(1))
                && !await Confirm(this, "Temporary media links", "Some media links expire within an hour and may need to be replaced.", "Queue anyway", _lifetime.Token))
                return;
            if (!_closed) Close(new MediaSelection(MediaTransferBridge.ExpandSubtitleChoices(jobs), queue));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (!_closed) _status.Text = "Selected media could not be prepared. " + ex.Message; }
        finally { _busy = false; if (!_closed) UpdateChoice(); }
    }

    private async Task LoadThumbnailAsync(Uri url)
    {
        try
        {
            CancellationToken ct = _lifetime.Token;
            using var http = new SecureHttpClient(EngineHost.MediaNetwork(maxConcurrent: 1));
            byte[]? bytes = await http.GetThumbnailAsync(url, ct);
            if (_closed || bytes is null) return;
            var bitmap = await Task.Run(() =>
            {
                using var data = SKData.CreateCopy(bytes);
                using var codec = SKCodec.Create(data);
                if (codec is null || (long)codec.Info.Width * codec.Info.Height > 4_000_000) return null;
                using var stream = new MemoryStream(bytes, writable: false);
                return Bitmap.DecodeToWidth(stream, Math.Min(420, codec.Info.Width));
            }, ct);
            if (_closed) { bitmap?.Dispose(); return; }
            _poster.Source = bitmap;
            _poster.IsVisible = bitmap is not null;
            _bitmap?.Dispose();
            _bitmap = bitmap;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or MediaResolverException
            or OperationCanceledException or HttpRequestException or ObjectDisposedException)
        { System.Diagnostics.Trace.WriteLine(ex.GetType().Name, "Media thumbnail"); }
    }
}
