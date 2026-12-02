using Avalonia;
using Avalonia.Automation;
using Avalonia.Layout;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Vesper.Engine;
using static VESPER.Dialogs;

namespace VESPER;

internal sealed record AddSelection(IReadOnlyList<Uri> Urls, IReadOnlyList<MediaDownloadChoice> Media, string Destination, bool QueueOnly);

internal sealed class AddDownloadDialog : VesperDialog
{
    private readonly VesperPreferences _preferences;
    private readonly TextBox _links;
    private readonly TextBox _destination;
    private readonly StackPanel _destinationPanel;
    private readonly VesperGlyph _destinationChevron;
    private readonly TextBlock _status;
    private readonly Border _linkFrame;
    private readonly Button _linkAction;
    private readonly VesperGlyph _linkActionIcon;
    private readonly Button _multiple;
    private readonly Button _discover;
    private readonly Button _queue;
    private readonly Button _download;
    private bool _multipleLinks;
    private bool _destinationChosen;
    private bool _suggestingDestination;

    internal AddDownloadDialog(VesperPreferences preferences, string? initial)
        : base("Add download", 508, 400, Glyph.Plus, "VESPER  /  Add download")
    {
        _preferences = preferences.Clone();
        Height = double.NaN;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 560;
        Body.Spacing = 8;
        Body.Margin = new Thickness(23, 16, 23, 14);

        Body.Children.Add(Heading("Add download"));
        Body.Children.Add(Text("Paste one or more HTTP or HTTPS links, one per line.", true));

        _links = new TextBox
        {
            Name = "downloadLinks",
            Text = initial?.Trim(),
            Watermark = "Paste a download link…",
            AcceptsReturn = false,
            TextWrapping = Avalonia.Media.TextWrapping.NoWrap,
            MinHeight = 0,
            Padding = new Thickness(11, 0, 5, 0),
            Classes = { "framed" }
        };
        AutomationProperties.SetName(_links, "Download link");
        _multiple = Button("Multiple links", ToggleMultipleLinks);
        _multiple.Classes.Add("link");
        _multiple.HorizontalAlignment = HorizontalAlignment.Right;
        var linkLabel = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4, 0, 0) };
        var label = Text("Download link");
        label.VerticalAlignment = VerticalAlignment.Center;
        linkLabel.Children.Add(label);
        Grid.SetColumn(_multiple, 1);
        linkLabel.Children.Add(_multiple);
        Body.Children.Add(linkLabel);
        _linkActionIcon = VesperGlyph.Create(Glyph.Clipboard, 17);
        _linkAction = AsyncButton("Paste link", async () =>
        {
            if (string.IsNullOrEmpty(_links.Text)) await PasteAsync();
            else _links.Clear();
            _links.Focus();
        });
        _linkAction.Content = _linkActionIcon;
        _linkAction.Classes.Add("quiet");
        _linkAction.Classes.Add("field-action");
        _linkAction.Margin = new Thickness(0, 5, 6, 0);
        _linkAction.VerticalAlignment = VerticalAlignment.Top;
        var linkEditor = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        linkEditor.Children.Add(_links);
        Grid.SetColumn(_linkAction, 1);
        linkEditor.Children.Add(_linkAction);
        _linkFrame = new Border
        {
            Classes = { "input-frame" }, Height = 43, CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1), Child = linkEditor
        };
        _linkFrame[!Border.BorderBrushProperty] = new DynamicResourceExtension("VesperBorder");
        _linkFrame[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperSurface");
        Body.Children.Add(_linkFrame);

        _status = Text("Enter a link to continue.", true);
        _status.FontSize = 11.5;
        _discover = Button("Find media", () => _ = DiscoverAsync());
        _discover.Classes.Add("link");
        var detection = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        _status.VerticalAlignment = VerticalAlignment.Center;
        detection.Children.Add(_status);
        Grid.SetColumn(_discover, 1);
        detection.Children.Add(_discover);
        Body.Children.Add(detection);

        var path = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        path.Classes.Add("muted");
        _destinationPanel = new StackPanel { IsVisible = false, Spacing = 7 };
        _destinationChevron = VesperGlyph.Create(Glyph.ChevronDown, 17);
        var destinationButton = Button("Save to", () => ShowDestinationEditor(!_destinationPanel.IsVisible));
        destinationButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        destinationButton.Name = "saveToToggle";
        AutomationProperties.SetName(destinationButton, "Choose download destination");
        var destinationSummary = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 8 };
        destinationSummary.Children.Add(VesperGlyph.Create(Glyph.Folder, 16, "VesperAmber"));
        var saveLabel = Text("Save to");
        saveLabel.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(saveLabel, 1);
        destinationSummary.Children.Add(saveLabel);
        Grid.SetColumn(path, 2);
        destinationSummary.Children.Add(path);
        Grid.SetColumn(_destinationChevron, 3);
        destinationSummary.Children.Add(_destinationChevron);
        destinationButton.Content = destinationSummary;
        Body.Children.Add(destinationButton);

        _destination = new TextBox { Name = "destinationFolder", Text = _preferences.DefaultFolder, MinHeight = 34 };
        AutomationProperties.SetName(_destination, "Download destination folder");
        void ShowDestination()
        {
            string folder = _destination.Text ?? "";
            path.Text = folder.Length > 54 ? "…" + folder[^53..] : folder;
            ToolTip.SetTip(destinationButton, folder);
        }
        _destination.TextChanged += (_, _) =>
        {
            if (!_suggestingDestination) _destinationChosen = true;
            ShowDestination();
        };
        ShowDestination();
        _destinationPanel.Children.Add(Text("Folder for this download", true));
        var destinationRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        destinationRow.Children.Add(_destination);
        var browse = AsyncButton("Browse…", ChooseDestinationAsync);
        Grid.SetColumn(browse, 1);
        destinationRow.Children.Add(browse);
        _destinationPanel.Children.Add(destinationRow);
        var reset = Button("Use default folder", () =>
        {
            _destinationChosen = true;
            _destination.Text = _preferences.DefaultFolder;
        });
        reset.Classes.Add("link");
        reset.HorizontalAlignment = HorizontalAlignment.Left;
        _destinationPanel.Children.Add(reset);
        Body.Children.Add(_destinationPanel);

        Footer.Children.Add(CancelButton());
        Footer.Children.Add(_queue = Button("Add to queue", () => Accept(true)));
        Footer.Children.Add(_download = Button("Download", () => Accept(false), true));
        _download.IsDefault = true;

        if (Lines().Length > 1) ToggleMultipleLinks();
        _links.TextChanged += (_, _) =>
        {
            if (!_multipleLinks && Lines().Length > 1) ToggleMultipleLinks();
            ApplySiteFolderSuggestion();
            InspectLinks();
        };
        _links.AddHandler(KeyDownEvent, OnLinkKeyDown, RoutingStrategies.Tunnel);
        Opened += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_links.Text) && await ReadClipboardAsync() is { } clipboard
                && string.IsNullOrWhiteSpace(_links.Text))
                SetLinkTextIfUseful(clipboard);
            _links.Focus();
            InspectLinks();
        };
        ApplySiteFolderSuggestion();
        InspectLinks();
    }

    private void ShowDestinationEditor(bool visible)
    {
        _destinationPanel.IsVisible = visible;
        _destinationChevron.RenderTransform = visible ? new RotateTransform(180) : null;
    }

    private string[] Lines() => (_links.Text ?? "").Split(['\r', '\n'],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void ToggleMultipleLinks()
    {
        if (_multipleLinks)
        {
            if (Lines().Length > 1)
            {
                _status.Text = "Remove the extra links before switching to a single link.";
                return;
            }
            _multipleLinks = false;
            _links.AcceptsReturn = false;
            _linkFrame.Height = 43;
            _links.Padding = new Thickness(11, 0, 5, 0);
            _links.VerticalContentAlignment = VerticalAlignment.Center;
            _multiple.Content = "Multiple links";
        }
        else
        {
            _multipleLinks = true;
            _links.AcceptsReturn = true;
            _linkFrame.Height = 102;
            _links.Padding = new Thickness(11, 8, 5, 8);
            _links.VerticalContentAlignment = VerticalAlignment.Top;
            _multiple.Content = "Single link";
        }
        InspectLinks();
    }

    private async void OnLinkKeyDown(object? sender, KeyEventArgs e)
    {
        if (_multipleLinks || e.Key != Key.V || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        e.Handled = true;
        if (await ReadClipboardAsync() is not { } text || !IsVisible) return;
        if (text.AsSpan().ContainsAny('\r', '\n')) ToggleMultipleLinks();
        _links.SelectedText = text;
    }

    private async Task PasteAsync()
    {
        string? clipboard = await ReadClipboardAsync();
        if (string.IsNullOrWhiteSpace(clipboard))
        {
            _status.Text = "There isn't usable text on the clipboard.";
            return;
        }
        SetLinkTextIfUseful(clipboard);
    }

    private async Task<string?> ReadClipboardAsync()
    {
        try
        {
            string? text = Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
            return text is { Length: > 0 and <= 32768 } ? text.Trim() : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
            or NotSupportedException or System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }

    private void SetLinkTextIfUseful(string text)
    {
        string[] candidates = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (candidates.Length is < 1 or > 200 || candidates.Any(candidate => !UrlPolicy.TryParse(candidate, out _, out _)))
        {
            _status.Text = "The clipboard text does not contain only web links.";
            return;
        }
        if (candidates.Length > 1 && !_multipleLinks) ToggleMultipleLinks();
        _links.Text = string.Join(Environment.NewLine, candidates);
    }

    private async Task ChooseDestinationAsync()
    {
        if (await ChooseFolder(this, "Download destination", _destination.Text) is not { } folder) return;
        _destinationChosen = true;
        _destination.Text = folder;
    }

    private void ApplySiteFolderSuggestion()
    {
        if (_destinationChosen) return;
        string[] links = Lines();
        string suggestion = _preferences.DefaultFolder;
        if (links.Length > 0 && links.All(link => UrlPolicy.TryParse(link, out _, out _)))
        {
            SiteRule? first = SiteRule.ForPage(_preferences.SiteRules, links[0]);
            if (first?.Folder is { Length: > 0 } folder
                && links.All(link =>
                {
                    SiteRule? rule = SiteRule.ForPage(_preferences.SiteRules, link);
                    return string.Equals(rule?.Host, first.Host, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(rule?.Folder, folder, PathSafety.PathComparison);
                }))
                suggestion = folder;
        }
        if (string.Equals(_destination.Text, suggestion, PathSafety.PathComparison)) return;
        _suggestingDestination = true;
        try { _destination.Text = suggestion; }
        finally { _suggestingDestination = false; }
    }

    private void InspectLinks()
    {
        string[] links = Lines();
        bool withinLimit = links.Length is > 0 and <= 200;
        Uri[] parsed = [];
        string? error = null;
        if (withinLimit)
        {
            var found = new List<Uri>();
            foreach (string link in links)
            {
                if (!UrlPolicy.TryParse(link, out Uri url, out string problem))
                {
                    error = problem;
                    break;
                }
                if (url.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
                {
                    error = "BitTorrent transfers are unavailable. Add a direct HTTP or HTTPS file link.";
                    break;
                }
                found.Add(url);
            }
            parsed = found.Distinct().ToArray();
        }
        else if (links.Length > 200)
        {
            error = "Enter no more than 200 links.";
        }

        bool hasMedia = parsed.Any(IsMediaLink);
        bool valid = withinLimit && error is null && parsed.Length > 0;
        bool direct = valid && !hasMedia && parsed.All(IsDirectFileLink);
        bool canDiscover = valid && (hasMedia || parsed.Length == 1);
        _discover.IsVisible = canDiscover;
        bool hasText = !string.IsNullOrEmpty(_links.Text);
        _linkActionIcon.Symbol = hasText ? Glyph.Close : Glyph.Clipboard;
        string actionName = hasText ? "Clear links" : "Paste link from clipboard";
        AutomationProperties.SetName(_linkAction, actionName);
        ToolTip.SetTip(_linkAction, actionName);
        _queue.IsVisible = _download.IsVisible = direct;
        _queue.IsEnabled = _download.IsEnabled = direct;

        if (links.Length == 0) _status.Text = "Enter a link to continue.";
        else if (error is not null) _status.Text = error;
        else if (!valid) _status.Text = "Enter between one and 200 HTTP or HTTPS links.";
        else if (hasMedia)
        {
            int mediaCount = parsed.Count(IsMediaLink);
            int fileCount = parsed.Length - mediaCount;
            _status.Text = fileCount == 0
                ? $"{mediaCount} media source{(mediaCount == 1 ? "" : "s")} ready to inspect."
                : $"{mediaCount} media source{(mediaCount == 1 ? "" : "s")} and {fileCount} direct file link{(fileCount == 1 ? "" : "s")}.";
            _discover.Content = "Find media";
        }
        else if (parsed.Length > 1)
        {
            _status.Text = $"{parsed.Length} direct file links. They will be checked when downloads start.";
        }
        else
        {
            _status.Text = "Direct file links are checked when downloads start. You can also inspect this page for media.";
        }
    }

    private async Task DiscoverAsync()
    {
        if (!TryParse(out Uri[] urls) || !TryGetDestination(out string destination)) return;
        bool hasMedia = urls.Any(IsMediaLink);
        Uri[] mediaUrls = hasMedia ? urls.Where(IsMediaLink).ToArray() : urls;
        Uri[] directUrls = hasMedia ? urls.Where(IsDirectFileLink).ToArray() : [];
        MediaDiscoveryDialog picker = mediaUrls.Length == 1
            ? new(_preferences, mediaUrls[0])
            : new(_preferences, mediaUrls);
        if (await Show<MediaSelection?>(picker, this) is not { } media)
        {
            if (directUrls.Length == 0 || !await Confirm(this, "Add the direct file links?",
                $"Media discovery was cancelled or found no supported streams. Add the {directUrls.Length} direct file link(s) instead?",
                "Add direct links")) return;
            Close(new AddSelection(directUrls, [], destination, QueueOnly: false));
            return;
        }
        Close(new AddSelection(directUrls, media.Jobs, destination, media.QueueOnly));
    }

    private void Accept(bool queueOnly)
    {
        if (!TryParse(out Uri[] urls) || !TryGetDestination(out string destination)) return;
        if (urls.Any(IsMediaLink))
        {
            _status.Text = "Choose Find media to select an available format for the media source.";
            return;
        }
        if (!urls.All(IsDirectFileLink))
        {
            _status.Text = "Use direct HTTP or HTTPS file links, or choose Find media for a supported media page.";
            return;
        }
        Close(new AddSelection(urls, [], destination, queueOnly));
    }

    private bool TryParse(out Uri[] urls)
    {
        string[] lines = Lines();
        if (lines.Length is 0 or > 200)
        {
            _status.Text = "Enter between one and 200 HTTP or HTTPS links.";
            urls = [];
            return false;
        }
        var parsed = new List<Uri>();
        foreach (string line in lines)
        {
            if (!UrlPolicy.TryParse(line, out Uri url, out string error))
            {
                _status.Text = error;
                urls = [];
                return false;
            }
            if (url.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
            {
                _status.Text = "BitTorrent transfers are unavailable. Add a direct HTTP or HTTPS file link.";
                urls = [];
                return false;
            }
            parsed.Add(url);
        }
        urls = parsed.Distinct().ToArray();
        if (urls.Length is 0 or > 200)
        {
            _status.Text = "Enter between one and 200 HTTP or HTTPS links.";
            return false;
        }
        return true;
    }

    private bool TryGetDestination(out string destination)
    {
        if (!PathSafety.TryGetFullPath(_destination.Text, out destination, out string problem))
        {
            _status.Text = problem;
            ShowDestinationEditor(true);
            _destination.Focus();
            return false;
        }
        if (!PathSafety.TryResolveFolder(destination, create: false, out _, out problem)
            && !problem.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
        {
            _status.Text = problem;
            ShowDestinationEditor(true);
            _destination.Focus();
            return false;
        }
        return true;
    }

    private static bool IsMediaLink(Uri url) =>
        MediaPageLinks.TryGetSite(url, out _) || url.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);

    private static bool IsDirectFileLink(Uri url) =>
        !IsMediaLink(url) && !url.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase);
}
