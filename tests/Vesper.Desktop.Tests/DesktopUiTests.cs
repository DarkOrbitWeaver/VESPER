using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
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
}
