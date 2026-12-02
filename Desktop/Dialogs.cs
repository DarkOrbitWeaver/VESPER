using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace VESPER;

internal static class Dialogs
{
    internal static TextBlock Text(string text, bool muted = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (muted) block.Classes.Add("muted");
        return block;
    }

    internal static TextBlock Heading(string text)
    {
        TextBlock block = Text(text);
        block.Classes.Add("heading");
        return block;
    }

    internal static Button Button(string text, Action click, bool primary = false)
    {
        var button = new Button { Content = text };
        if (primary) button.Classes.Add("primary");
        button.Click += (_, _) => click();
        return button;
    }

    internal static Button AsyncButton(string text, Func<Task> click, bool primary = false)
    {
        var button = Button(text, () => { }, primary);
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await click(); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    internal static Button WithIcon(Button button, Glyph icon)
    {
        if (button.Content is string text)
        {
            TextBlock caption = Text(text);
            caption.TextWrapping = TextWrapping.NoWrap;
            caption.VerticalAlignment = VerticalAlignment.Center;
            string ink = button.Classes.Contains("primary") ? "VesperActionInk"
                : icon == Glyph.Trash ? "VesperRed" : "VesperMutedGreen";
            button.Content = Row(VesperGlyph.Create(icon, 16, ink), caption);
            AutomationProperties.SetName(button, text);
        }
        return button;
    }

    internal static StackPanel Row(params Control[] controls)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (Control control in controls) panel.Children.Add(control);
        return panel;
    }

    internal static async Task<string?> ChooseFolder(Window owner, string title, string? initial = null)
    {
        var provider = owner.StorageProvider;
        var options = new FolderPickerOpenOptions { Title = title };
        if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial))
            options.SuggestedStartLocation = await provider.TryGetFolderFromPathAsync(initial);
        foreach (var folder in await provider.OpenFolderPickerAsync(options))
        {
            using (folder) return folder.TryGetLocalPath();
        }
        return null;
    }

    internal static async Task<string?> OpenFile(Window owner, string title, params string[] patterns)
    {
        var options = new FilePickerOpenOptions { Title = title };
        if (patterns.Length > 0) options.FileTypeFilter = [new FilePickerFileType(title) { Patterns = patterns }];
        foreach (var file in await owner.StorageProvider.OpenFilePickerAsync(options))
        {
            using (file) return file.TryGetLocalPath();
        }
        return null;
    }

    internal static async Task<string?> SaveFile(Window owner, string title, string name, string extension)
    {
        using var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title, SuggestedFileName = name, DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(title) { Patterns = ["*." + extension] }],
            ShowOverwritePrompt = true
        });
        return file?.TryGetLocalPath();
    }

    internal static async Task<bool> Confirm(Window owner, string title, string detail, string accept, CancellationToken ct = default)
    {
        var dialog = new VesperDialog(title);
        dialog.Body.Children.Add(Text(detail));
        dialog.Footer.Children.Add(dialog.CancelButton());
        dialog.Footer.Children.Add(Button(accept, () => dialog.Close(true), true));
        return await Show<bool>(dialog, owner, ct);
    }

    internal static async Task Message(Window owner, string title, string detail)
    {
        var dialog = new VesperDialog(title) { Height = double.NaN, SizeToContent = SizeToContent.Height, MaxHeight = 560 };
        var message = Text(detail);
        message.TextWrapping = TextWrapping.Wrap;
        dialog.Body.Children.Add(message);
        dialog.Footer.Children.Add(Button("Close", () => dialog.Close(), true));
        await Show<object?>(dialog, owner);
    }

    internal static async Task<string?> Prompt(Window owner, string title, string label, string initial, string accept)
    {
        var dialog = new VesperDialog(title);
        dialog.Body.Children.Add(Text(label));
        var input = new TextBox { Text = initial };
        dialog.Body.Children.Add(input);
        var confirm = Button(accept, () => dialog.Close(input.Text), true);
        confirm.IsDefault = true;
        dialog.Footer.Children.Add(dialog.CancelButton());
        dialog.Footer.Children.Add(confirm);
        dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };
        return await Show<string?>(dialog, owner);
    }

    internal static async Task<T> Show<T>(Window dialog, Window owner, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var registration = ct.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close();
        }));
        try { return await dialog.ShowDialog<T>(owner); }
        finally { ct.ThrowIfCancellationRequested(); }
    }
}

internal class VesperDialog : Window
{
    internal StackPanel Body { get; } = new() { Spacing = 12, Margin = new Thickness(22, 12) };
    internal ScrollViewer BodyHost { get; } = new();
    internal StackPanel Footer { get; } = new()
    {
        Orientation = Orientation.Horizontal, Spacing = 8,
        HorizontalAlignment = HorizontalAlignment.Right
    };
    internal ContentControl FooterHost { get; } = new()
    {
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        VerticalContentAlignment = VerticalAlignment.Center,
        Margin = new Thickness(24, 15, 24, 16)
    };

    protected VesperDialog() : this("VESPER") { }

    internal VesperDialog(string title, double width = 540, double height = 420, Glyph symbol = Glyph.Info, string? captionText = null)
    {
        Title = title + " — VESPER";
        Width = width;
        Height = height;
        MinWidth = Math.Min(width, 420);
        MinHeight = 220;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        CanResize = false;
        SystemDecorations = SystemDecorations.None;
        this[!BackgroundProperty] = new DynamicResourceExtension("VesperBack");

        var shell = new Border { Padding = new Thickness(1), Margin = new Thickness(1), CornerRadius = new CornerRadius(12) };
        shell[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperBorder");
        var surface = new Border { CornerRadius = new CornerRadius(11), ClipToBounds = true };
        surface[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperSurface");
        var layout = new DockPanel();

        var header = new Border { Height = 43, BorderThickness = new Thickness(0, 0, 0, 1) };
        header[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperBack");
        header[!Border.BorderBrushProperty] = new DynamicResourceExtension("VesperDivider");
        var headerLayout = new Grid();
        headerLayout.Children.Add(new BotanicalBackdrop
        {
            Scene = BotanicalScene.Dialog, IsVisible = App.ShowsBotanicalArt, IsHitTestVisible = false
        });
        var headerContent = new Grid { ColumnDefinitions = new ColumnDefinitions("29,*,30"), Margin = new Thickness(15, 0, 12, 0) };
        VesperGlyph icon = VesperGlyph.Create(symbol, 18, symbol == Glyph.Info ? "VesperLink" : "VesperMutedGreen");
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        icon.VerticalAlignment = VerticalAlignment.Center;
        headerContent.Children.Add(icon);

        var caption = new TextBlock
        {
            Text = captionText ?? title, FontSize = 12, FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            IsHitTestVisible = false, Margin = new Thickness(0, 0, 10, 0)
        };
        Grid.SetColumn(caption, 1);
        headerContent.Children.Add(caption);

        var close = new Button
        {
            Content = VesperGlyph.Create(Glyph.Close, 17, "VesperMuted"), Classes = { "quiet", "dialog-close" },
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(close, "Close dialog");
        AutomationProperties.SetName(close, "Close dialog");
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 2);
        headerContent.Children.Add(close);
        headerLayout.Children.Add(headerContent);
        header.Child = headerLayout;
        DockPanel.SetDock(header, Dock.Top);
        var footer = new Grid
        {
            RowDefinitions = new RowDefinitions
            {
                new(GridLength.Auto), new(GridLength.Auto)
            }
        };
        var footerDivider = new Border { Height = 1, Margin = new Thickness(24, 0) };
        footerDivider[!Border.BackgroundProperty] = new DynamicResourceExtension("VesperDivider");
        footer.Children.Add(footerDivider);
        Grid.SetRow(FooterHost, 1);
        footer.Children.Add(FooterHost);
        FooterHost.Content = Footer;
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(header);
        layout.Children.Add(footer);
        BodyHost.Content = Body;
        layout.Children.Add(BodyHost);
        surface.Child = layout;
        shell.Child = surface;
        Content = shell;
        this[!ForegroundProperty] = new DynamicResourceExtension("VesperInk");
        header.PointerPressed += (_, e) =>
        {
            if (e.GetPosition(header).X < header.Bounds.Width - 48 && e.GetCurrentPoint(header).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape) { Close(); e.Handled = true; }
        };
    }

    internal Button CancelButton(string label = "Cancel")
    {
        var button = Dialogs.Button(label, () => Close());
        button.IsCancel = true;
        return button;
    }
}
