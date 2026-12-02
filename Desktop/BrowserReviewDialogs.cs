using Avalonia.Automation;
using Avalonia.Controls;
using Vesper.Engine;
using static VESPER.Dialogs;

namespace VESPER;

internal class QuickDownloadDialog : VesperDialog
{
    internal enum Outcome { Cancel, Download, Queue }

    internal Outcome Result { get; private set; }
    internal string Destination { get; private set; }
    protected TextBox DestinationInput { get; }
    protected TextBlock Status { get; }
    protected Button DownloadButton { get; }
    protected Button QueueButton { get; }
    private readonly long? _size;
    private readonly string _reviewMessage = "Review the file details and destination before accepting this browser download.";

    internal QuickDownloadDialog(VesperPreferences preferences, string title, string detail, long? size,
        double height = 345, bool batch = false)
        : base(batch ? "Review files" : "Quick download", batch ? 680 : 508, height, Glyph.Download,
            batch ? "VESPER  /  Review files" : "VESPER  /  Quick download")
    {
        _size = size;
        Destination = preferences.DefaultFolder;
        var heading = Text(title);
        heading.FontSize = 14;
        heading.FontWeight = Avalonia.Media.FontWeight.SemiBold;
        Body.Children.Add(heading);
        if (detail.Length > 0) Body.Children.Add(Text(detail, true));
        if (size is long bytes) Body.Children.Add(Text($"Reported size: {Formatting.Bytes(bytes)}", true));

        Body.Children.Add(Text("Save to", true));
        DestinationInput = new TextBox
        {
            Name = "destinationFolder",
            Text = Destination,
            MinWidth = 260
        };
        AutomationProperties.SetName(DestinationInput, "Destination folder");
        DestinationInput.TextChanged += (_, _) => CheckSpace();
        var destinationRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions
            {
                new(new GridLength(1, GridUnitType.Star)), new(GridLength.Auto)
            },
            ColumnSpacing = 8
        };
        destinationRow.Children.Add(DestinationInput);
        var browse = AsyncButton("Browse…", ChooseFolderAsync);
        Grid.SetColumn(browse, 1);
        destinationRow.Children.Add(browse);
        Body.Children.Add(destinationRow);

        Status = Text(_reviewMessage, true);
        Body.Children.Add(Status);

        Footer.Children.Add(CancelButton("Keep in browser"));
        Footer.Children.Add(QueueButton = Button("Queue", () => Accept(Outcome.Queue)));
        Footer.Children.Add(DownloadButton = Button("Download", () => Accept(Outcome.Download), true));
        DownloadButton.IsDefault = true;
        CheckSpace();
    }

    protected void Accept(Outcome outcome)
    {
        if (!PathSafety.TryGetFullPath(DestinationInput.Text, out string full, out string problem))
        {
            Status.Text = problem;
            DestinationInput.Focus();
            return;
        }
        if (!PathSafety.TryResolveFolder(full, create: false, out _, out problem)
            && !problem.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
        {
            Status.Text = problem;
            DestinationInput.Focus();
            return;
        }
        Destination = full;
        Result = outcome;
        Close();
    }

    private async Task ChooseFolderAsync()
    {
        if (await ChooseFolder(this, "Download destination", DestinationInput.Text) is { } folder)
            DestinationInput.Text = folder;
    }

    private void CheckSpace()
    {
        if (_size is not long size) return;
        if (!PathSafety.TryGetFullPath(DestinationInput.Text, out string full, out _))
        {
            Status.Text = _reviewMessage;
            return;
        }
        try
        {
            string? root = Path.GetPathRoot(full);
            if (root is null) return;
            long free = new DriveInfo(root).AvailableFreeSpace;
            if (free < size)
                Status.Text = $"Not enough free space on {root}: {Formatting.Bytes(size)} needed, {Formatting.Bytes(free)} available.";
            else Status.Text = _reviewMessage;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Status.Text = _reviewMessage;
        }
    }
}

internal sealed class BatchReviewDialog : QuickDownloadDialog
{
    private readonly HashSet<int> _selected = [];
    private readonly HashSet<int> _checksums = [];
    private readonly IReadOnlyList<BridgeItem> _items;
    private readonly CheckBox[] _itemChecks;
    private readonly CheckBox?[] _trustChecks;
    private readonly TextBlock _selectionStatus;

    internal IReadOnlySet<int> SelectedIndices => _selected;
    internal IReadOnlySet<int> TrustedChecksumIndices => _checksums.Where(_selected.Contains).ToHashSet();

    internal BatchReviewDialog(VesperPreferences preferences, IReadOnlyList<BridgeItem> items)
        : base(preferences, $"Review {items.Count} proposed downloads",
            "Choose which files VESPER may add. Each page supplied checksum is shown in full and starts unchecked.", null, 573, batch: true)
    {
        _items = items;
        var list = new StackPanel { Spacing = 10 };
        var selectAll = Button("Select all", () => SetAll(true));
        var selectNone = Button("Select none", () => SetAll(false));
        Body.Children.Add(Row(selectAll, selectNone));

        _itemChecks = new CheckBox[items.Count];
        _trustChecks = new CheckBox?[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            int index = i;
            BridgeItem item = items[index];
            string title = item.ReviewLabel ?? item.FileName ?? FileNames.FromUrl(new Uri(item.Url));
            var group = new StackPanel { Spacing = 4 };
            var selected = new CheckBox { Content = title, IsChecked = true };
            _selected.Add(index);
            AutomationProperties.SetName(selected, $"Accept {title}");
            selected.IsCheckedChanged += (_, _) => UpdateSelection(index);
            _itemChecks[index] = selected;
            group.Children.Add(selected);

            if (Uri.TryCreate(item.Url, UriKind.Absolute, out Uri? url))
            {
                string kind = item.ReviewType ?? item.Kind.ToString();
                string duration = item.ReviewDurationSeconds is double seconds
                    ? $" · {Formatting.Eta(TimeSpan.FromSeconds(seconds))}"
                    : kind.Contains("video", StringComparison.OrdinalIgnoreCase) || kind.Contains("audio", StringComparison.OrdinalIgnoreCase)
                        ? " · duration unknown" : "";
                group.Children.Add(Text($"{kind}{duration}  ·  {url.IdnHost}", true));
            }

            if (item.Sha256 is { Length: > 0 } checksum)
            {
                string source = PageHost(item.Referer);
                group.Children.Add(Text($"Page supplied SHA-256 from {source}", true));
                var checksumText = new TextBox
                {
                    Text = checksum,
                    IsReadOnly = true,
                    AcceptsReturn = true,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    MinHeight = 48,
                    MaxHeight = 72
                };
                AutomationProperties.SetName(checksumText, $"Full SHA-256 checksum for {title}");
                group.Children.Add(checksumText);
                var trust = new CheckBox
                {
                    Content = "Trust this checksum for verification",
                    IsChecked = false
                };
                AutomationProperties.SetName(trust, $"Trust the page supplied checksum for {title}");
                trust.IsCheckedChanged += (_, _) =>
                {
                    if (trust.IsChecked == true && selected.IsChecked == true) _checksums.Add(index);
                    else _checksums.Remove(index);
                };
                _trustChecks[index] = trust;
                group.Children.Add(trust);
            }

            var divider = new Border { Height = 1, Margin = new Avalonia.Thickness(0, 2) };
            divider[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("VesperBorder");
            group.Children.Add(divider);
            list.Children.Add(group);
        }
        Body.Children.Add(list);

        _selectionStatus = Text("", true);
        Body.Children.Add(_selectionStatus);
        Body.Children.Add(Text("VESPER verifies a trusted checksum before publishing the file. If it does not match, the file stays in the list for review.", true));
        UpdateSelectionStatus();
    }

    private void SetAll(bool selected)
    {
        for (int i = 0; i < _itemChecks.Length; i++) _itemChecks[i].IsChecked = selected;
    }

    private void UpdateSelection(int index)
    {
        if (_itemChecks[index].IsChecked == true)
        {
            _selected.Add(index);
        }
        else
        {
            _selected.Remove(index);
            _checksums.Remove(index);
            if (_trustChecks[index] is { } trust) trust.IsChecked = false;
        }
        UpdateSelectionStatus();
    }

    private void UpdateSelectionStatus()
    {
        _selectionStatus.Text = $"{_selected.Count} of {_items.Count} files selected.";
        DownloadButton.IsEnabled = QueueButton.IsEnabled = _selected.Count > 0;
        for (int i = 0; i < _trustChecks.Length; i++)
            if (_trustChecks[i] is { } trust) trust.IsEnabled = _itemChecks[i].IsChecked == true;
    }

    private static string PageHost(string? referer) => UrlPolicy.TryParse(referer, out Uri page, out _)
        ? $"{page.Scheme}://{page.Authority}" : "the referring page";
}
