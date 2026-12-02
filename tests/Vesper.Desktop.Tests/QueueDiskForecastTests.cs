using VESPER;
using Vesper.Engine;

namespace Vesper.Desktop.Tests;

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Uses Windows volume paths.";
    }
}

public sealed class QueueDiskForecastTests
{
    [WindowsFact]
    public void Known_direct_downloads_are_grouped_by_volume_and_subtract_saved_bytes()
    {
        JobSnapshot[] jobs =
        [
            Job("C:\\downloads", 1000, committed: 200),
            Job("C:\\other", 2000),
            Job("D:\\media", 10_000, output: MediaOutput.Wav, committed: 3000),
            Job("C:\\done", 9000, state: JobState.Completed)
        ];
        var available = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase)
        {
            ["C:\\"] = 5000,
            ["D:\\"] = 500
        };

        IReadOnlyList<DiskForecastVolume> result = QueueDiskForecast.Calculate(jobs, available, safetyReserveBytes: 100);

        DiskForecastVolume c = Assert.Single(result, volume => volume.Root == "C:\\");
        Assert.Equal(2800, c.KnownRemainingBytes);
        Assert.Equal(100, c.SafetyReserveBytes);
        Assert.Equal(2900, c.RequiredBytes);
        Assert.Equal(5000, c.AvailableBytes);
        Assert.False(c.IsShort);

        DiskForecastVolume d = Assert.Single(result, volume => volume.Root == "D:\\");
        Assert.Equal(0, d.KnownRemainingBytes);
        Assert.Equal(1, d.UnknownJobs);
        Assert.Equal(500, d.AvailableBytes);
    }

    [WindowsFact]
    public void A_different_destination_drive_needs_space_for_the_whole_file()
    {
        JobSnapshot[] jobs = [new()
        {
            Kind = JobKind.Http, Output = MediaOutput.Original, State = JobState.Downloading,
            PartialPath = "C:\\appdata\\partials\\file.vpart", Destination = "D:\\downloads",
            TotalBytes = 1000, CommittedBytes = 600
        }];

        var volumes = QueueDiskForecast.Calculate(jobs, new Dictionary<string, long?>(), safetyReserveBytes: 100);

        Assert.Equal(new[] { "C:\\", "D:\\" }, QueueDiskForecast.VolumeRoots(jobs));
        Assert.Equal(500, Assert.Single(volumes, volume => volume.Root == "C:\\").RequiredBytes);
        Assert.Equal(1100, Assert.Single(volumes, volume => volume.Root == "D:\\").RequiredBytes);
    }

    [WindowsFact]
    public void Forecast_marks_only_volumes_below_the_known_requirement()
    {
        JobSnapshot[] jobs = [Job("C:\\downloads", 1000)];
        IReadOnlyList<DiskForecastVolume> shortByOne = QueueDiskForecast.Calculate(jobs,
            new Dictionary<string, long?> { ["C:\\"] = 1099 }, 100);
        IReadOnlyList<DiskForecastVolume> enough = QueueDiskForecast.Calculate(jobs,
            new Dictionary<string, long?> { ["C:\\"] = 1100 }, 100);

        Assert.True(Assert.Single(shortByOne).IsShort);
        Assert.False(Assert.Single(enough).IsShort);
        Assert.Equal("Low disk space on C:", QueueDiskForecast.Summary(shortByOne));
        Assert.Contains("free for this queue", QueueDiskForecast.Details(shortByOne));
    }

    [WindowsFact]
    public void Unknown_sizes_and_unavailable_free_space_do_not_signal_a_shortage()
    {
        JobSnapshot[] jobs =
        [
            Job("C:\\downloads", 1000),
            Job("C:\\downloads", 20_000, output: MediaOutput.Wav)
        ];
        IReadOnlyList<DiskForecastVolume> forecast = QueueDiskForecast.Calculate(jobs,
            new Dictionary<string, long?> { ["C:\\"] = null }, 64 * 1024 * 1024);

        DiskForecastVolume volume = Assert.Single(forecast);
        Assert.Equal(1, volume.UnknownJobs);
        Assert.False(volume.IsShort);
    }

    private static JobSnapshot Job(string destination, long? total, long committed = 0,
        MediaOutput output = MediaOutput.Original, JobState state = JobState.Queued) => new()
    {
        Id = Guid.NewGuid(),
        Kind = JobKind.Http,
        Output = output,
        Destination = destination,
        TotalBytes = total,
        CommittedBytes = committed,
        State = state
    };

}
