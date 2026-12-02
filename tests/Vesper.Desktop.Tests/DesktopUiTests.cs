using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VESPER;
using Vesper.Engine;

[assembly: AvaloniaTestApplication(typeof(Vesper.Desktop.Tests.DesktopUiTests))]

namespace Vesper.Desktop.Tests;

public sealed class DesktopUiTests
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());

    [AvaloniaFact]
    public async Task A_large_queue_realizes_only_visible_rows_and_can_scroll_to_the_end()
    {
        var desktop = new ClassicDesktopStyleApplicationLifetime();
        var preferences = new VesperPreferences();
        App.ApplyAppearance(preferences);
        var window = new MainWindow(desktop, preferences, null);
        window.ConfigurePreview(["--rows", "2000"]);
        window.Show();
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var list = window.FindControl<ListBox>("Downloads")!;
            var panel = Assert.Single(list.GetVisualDescendants().OfType<VirtualizingStackPanel>());
            var header = window.FindControl<Grid>("DownloadColumns")!;
            var viewport = Assert.Single(list.GetVisualDescendants().OfType<ScrollViewer>());
            Assert.Equal(viewport.Viewport.Width, header.Bounds.Width, precision: 1);
            Assert.InRange(panel.LastRealizedIndex - panel.FirstRealizedIndex + 1, 1, 32);
            list.ScrollIntoView(1999);
            window.UpdateLayout();
            Assert.Equal(1999, panel.LastRealizedIndex);
        }
        finally
        {
            window.Release();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Media_discovery_constructs_a_dialog_with_its_footer_controls()
    {
        var preferences = new VesperPreferences();
        App.ApplyAppearance(preferences);
        var dialog = new MediaDiscoveryDialog(preferences, new Uri("https://example.com/video"));
        try
        {
            Assert.Contains(dialog.Footer.Children.OfType<Button>(), button => AutomationProperties.GetName(button) == "Download");
            Assert.IsType<Grid>(dialog.FooterHost.Content);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public void Recovery_details_fit_the_explanation_and_fields_above_the_actions()
    {
        string directory = Directory.CreateTempSubdirectory("vesper-details-").FullName;
        try
        {
            using var engine = DownloadEngine.Start(new EngineOptions { DataDirectory = directory });
            var preferences = new VesperPreferences();
            App.ApplyAppearance(preferences);
            var dialog = new DownloadDetailsDialog(engine, preferences, new JobSnapshot
            {
                Id = Guid.NewGuid(), State = JobState.NeedsAttention, Kind = JobKind.Hls,
                FileName = "Recording.mp4", Destination = directory, PartialPath = Path.Combine(directory, "capture.partial"),
                Message = "MP4 output does not support a zero-length media edit. Nothing was published; saved data was kept.",
                TotalBytes = 100, CommittedBytes = 100, ProgressBytes = 100,
                OriginalPageUrl = "https://example.com/video", MediaQuality = "Browser authenticated stream"
            });
            dialog.Show();
            try
            {
                dialog.UpdateLayout();
                var scroll = Assert.Single(dialog.GetVisualDescendants().OfType<ScrollViewer>());
                Assert.True(scroll.Extent.Height <= scroll.Viewport.Height + 1);
                Assert.Contains(dialog.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Start over…"));
            }
            finally { dialog.Close(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaFact]
    public void Settings_sidebar_changes_the_visible_page()
    {
        string directory = Directory.CreateTempSubdirectory("vesper-settings-page-").FullName;
        try
        {
            using var engine = DownloadEngine.Start(new EngineOptions { DataDirectory = directory });
            var preferences = new VesperPreferences();
            App.ApplyAppearance(preferences);
            var dialog = new SettingsDialog(preferences, engine, _ => Task.CompletedTask, _ => Task.CompletedTask);
            dialog.Show();
            try
            {
                var appearance = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                    item => AutomationProperties.GetName(item) == "Appearance");
                appearance.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                dialog.UpdateLayout();
                Assert.Contains(dialog.GetVisualDescendants().OfType<CheckBox>(),
                    item => Equals(item.Content, "Botanical illustrations"));
            }
            finally { dialog.Close(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [AvaloniaFact]
    public async Task Queue_clicks_and_arrow_keys_do_not_check_downloads()
    {
        var preferences = new VesperPreferences();
        App.ApplyAppearance(preferences);
        var window = new MainWindow(new ClassicDesktopStyleApplicationLifetime(), preferences, null);
        window.ConfigurePreview(["--rows", "3"]);
        window.Show();
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var list = window.FindControl<ListBox>("Downloads")!;
            var container = Assert.IsAssignableFrom<ListBoxItem>(list.ContainerFromIndex(0));
            var activity = Assert.Single(container.GetVisualDescendants().OfType<TextBlock>(),
                view => view.Text is "Completed" or "Paused");
            var check = Assert.Single(container.GetVisualDescendants().OfType<CheckBox>());
            bool contextRequested = false;
            list.AddHandler(Control.ContextRequestedEvent,
                (_, _) => contextRequested = true, RoutingStrategies.Bubble, handledEventsToo: true);

            Click(window, activity, MouseButton.Left);
            Assert.Empty(list.SelectedItems!);
            Click(window, activity, MouseButton.Right);
            Assert.True(contextRequested);
            Assert.Empty(list.SelectedItems!);
            Click(window, check, MouseButton.Left);
            Assert.Single(list.SelectedItems!);
            Click(window, activity, MouseButton.Left);
            PressKey(window, Key.Down);
            Assert.True(list.ContainerFromIndex(1)!.IsFocused);
            Assert.Single(list.SelectedItems!);
            PressKey(window, Key.Space);
            Assert.Equal(2, list.SelectedItems!.Count);
        }
        finally
        {
            window.Release();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Add_download_centers_single_links_and_switches_the_inline_action()
    {
        var preferences = new VesperPreferences();
        App.ApplyAppearance(preferences);
        var dialog = new AddDownloadDialog(preferences, "https://example.com/forest.zip");
        dialog.Show();
        try
        {
            var input = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>(), item => item.Name == "downloadLinks");
            Assert.Equal(VerticalAlignment.Center, input.VerticalContentAlignment);
            Assert.Equal(43, Assert.IsType<Border>(input.Parent!.Parent).Height);
            var inlineAction = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                button => AutomationProperties.GetName(button) == "Clear links");
            Assert.Same(input.Parent, inlineAction.Parent);
            Click(dialog, inlineAction, MouseButton.Left);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(string.IsNullOrEmpty(input.Text));
            Assert.Equal("Paste link from clipboard", AutomationProperties.GetName(inlineAction));
            var multiple = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "Multiple links"));
            Click(dialog, multiple, MouseButton.Left);
            Assert.True(input.AcceptsReturn);
            Assert.Equal(VerticalAlignment.Top, input.VerticalContentAlignment);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public async Task Dropdown_and_submenu_use_the_botanical_palette()
    {
        App.ApplyAppearance(new VesperPreferences { Theme = ThemeChoice.Light });
        var choice = new ComboBox { ItemsSource = new[] { "All", "Paused", "Completed" }, SelectedIndex = 0 };
        var launcher = new Button { Content = "Menu" };
        var choices = new StackPanel { Children = { choice, launcher } };
        var window = new Window { Content = choices, Width = 420, Height = 300 };
        window.Show();
        try
        {
            Click(window, choice, MouseButton.Left);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(choice.IsDropDownOpen);
            var popup = Assert.Single(choice.GetVisualDescendants().OfType<Popup>());
            var frame = Assert.IsType<Border>(popup.Child);
            Assert.Same(App.PaletteBrush("VesperSurface"), frame.Background);
            var firstChoice = Assert.IsAssignableFrom<ComboBoxItem>(choice.ContainerFromIndex(0));
            Assert.Same(App.PaletteBrush("VesperSelection"), firstChoice.Background);
            choice.IsDropDownOpen = false;

            var item = new MenuItem { Header = "Bandwidth", Classes = { "submenu" } };
            item.Items.Add(new MenuItem { Header = "Unlimited" });
            var menu = new ContextMenu();
            menu.Items.Add(item);
            menu.Open(launcher);
            item.IsSubMenuOpen = true;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var submenu = Assert.Single(item.GetVisualDescendants().OfType<Popup>());
            Assert.True(submenu.IsOpen);
            Assert.Same(App.PaletteBrush("VesperSurface"), Assert.IsType<Border>(submenu.Child).Background);
            menu.Close();
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Dropdown_options_accept_pointer_input_across_the_row_immediately(int index)
    {
        App.ApplyAppearance(new VesperPreferences { Theme = ThemeChoice.Light });
        var choice = new ComboBox { ItemsSource = new[] { "Extra compact", "Compact", "Comfortable" }, SelectedIndex = 1 };
        var window = new Window { Content = new StackPanel { Children = { choice } }, Width = 420, Height = 300 };
        window.Show();
        try
        {
            Click(window, choice, MouseButton.Left);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.True(choice.IsDropDownOpen);
            var option = Assert.IsAssignableFrom<ComboBoxItem>(choice.ContainerFromIndex(index));
            var top = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(option));
            var point = option.TranslatePoint(new Point(option.Bounds.Width - 12, option.Bounds.Height / 2), top)!.Value;

            top.MouseMove(point, RawInputModifiers.None);
            Assert.True(option.IsPointerOver);
            Assert.Same(App.PaletteBrush("VesperSecondary"), option.Background);
            top.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            top.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            Assert.Equal(index, choice.SelectedIndex);
            Assert.False(choice.IsDropDownOpen);
        }
        finally { window.Close(); }
    }

    private static void Click(Window window, Control control, MouseButton button)
    {
        var center = new Point(control.Bounds.Width / 2, control.Bounds.Height / 2);
        Point point = control.TranslatePoint(center, window)!.Value;
        window.MouseDown(point, button, RawInputModifiers.None);
        window.MouseUp(point, button, RawInputModifiers.None);
    }

    private static void PressKey(Window window, Key key)
    {
        window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, "");
        window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, "");
    }
}
