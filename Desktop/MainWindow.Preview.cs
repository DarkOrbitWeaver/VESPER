using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace VESPER;

internal sealed partial class MainWindow
{
    internal void ConfigurePreview(string[] args)
    {
        if (args.Contains("--dark"))
        {
            _preferences.Theme = ThemeChoice.Dark;
            ApplyAppearance();
        }
        int argument = Array.IndexOf(args, "--rows");
        int count = argument >= 0 && argument + 1 < args.Length && int.TryParse(args[argument + 1], out int value)
            ? Math.Clamp(value, 0, 100_000) : 2_000;
        for (int index = 0; index < count; index++)
        {
            var row = new DownloadItem
            {
                Id = Guid.NewGuid(), Name = $"Sample download {index:D5}.mp4", FileType = "Video",
                Size = "152 MB", Status = index % 4 == 0 ? JobStatus.Completed : JobStatus.Paused, Percent = index % 101
            };
            _rows.Add(row.Id, row);
        }
        RefreshList();
        int selectedArgument = Array.IndexOf(args, "--selected");
        if (selectedArgument >= 0)
        {
            int selectedCount = selectedArgument + 1 < args.Length && int.TryParse(args[selectedArgument + 1], out int requested)
                ? Math.Clamp(requested, 0, count) : Math.Min(175, count);
            if (selectedCount > 0) Downloads.Selection.SelectRange(0, selectedCount - 1);
        }
        if (args.Contains("--benchmark-scroll")) Opened += (_, _) =>
            Dispatcher.UIThread.Post(async () => await MeasureScrollAsync(count), DispatcherPriority.Background);
    }

    private async Task MeasureScrollAsync(int rows)
    {
        if (rows == 0) { _desktop.Shutdown(2); return; }
        const int iterations = 120;
        var samples = new double[iterations];
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        int realized = 0;
        for (int index = 0; index < iterations; index++)
        {
            long start = Stopwatch.GetTimestamp();
            Downloads.ScrollIntoView((index * 37) % rows);
            UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
            samples[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var panel = Downloads.GetVisualDescendants().OfType<VirtualizingStackPanel>().FirstOrDefault();
            if (panel is not null)
                realized = Math.Max(realized, panel.LastRealizedIndex - panel.FirstRealizedIndex + 1);
        }
        Array.Sort(samples);
        Console.WriteLine(FormattableString.Invariant(
            $"{{\"rows\":{rows},\"scrollSamples\":{iterations},\"realizedRowsMax\":{realized},\"layoutMedianMs\":{samples[iterations / 2]:F2},\"layoutP95Ms\":{samples[(int)(iterations * .95) - 1]:F2}}}"));
        _desktop.Shutdown();
    }
}
