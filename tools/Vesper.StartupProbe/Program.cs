using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using VESPER;
using Vesper.Engine;

namespace Vesper.StartupProbe;

// Deliberately separate executable: real settings, engine, form and first paint,
// but no single-instance activation, native registration or daily user profile.
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        long entered = Stopwatch.GetTimestamp();
        try
        {
            if (args is ["--torrent-picker-qa", string captureDirectory])
                return NativeDesktopChecks.TorrentPicker(captureDirectory);
            if (args is ["--local-torrent-compare", string fixture, string port, string digest])
                return NativeDesktopChecks.LocalTorrentComparison(fixture, int.Parse(port, System.Globalization.CultureInfo.InvariantCulture), digest).GetAwaiter().GetResult();
            if (args is ["--torrent-qa"])
                return NativeDesktopChecks.TorrentsAsync().GetAwaiter().GetResult();
            if (args is ["--public-torrent-qa", string metadataPath])
                return NativeDesktopChecks.PublicTorrentAsync(metadataPath).GetAwaiter().GetResult();
            if (args is [string browserMode, string node, string script, string helper, string chrome]
                && browserMode is ("--browser-qa" or "--browser-media-qa" or "--browser-variants-qa" or "--browser-archive-qa"))
                return NativeDesktopChecks.Browser(node, script, helper, chrome, browserMode == "--browser-media-qa", browserMode == "--browser-variants-qa", browserMode == "--browser-archive-qa");
            if (args is not [string command, string directory])
                throw new ArgumentException("Expected --seed or --measure and an isolated fixture directory.");
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (!string.Equals(Path.GetDirectoryName(root), temp, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(root).StartsWith("vesper-startup-qa-", StringComparison.Ordinal)
                || !Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Fixture must be a dedicated temporary directory.");
            Environment.SetEnvironmentVariable("VESPER_TEST_DATA_DIRECTORY", root);
            string marker = Path.Combine(root, "startup-fixture");
            string downloads = Path.Combine(root, "downloads");
            if (command is "--seed" or "--seed-populated")
            {
                if (Directory.EnumerateFileSystemEntries(root).Any())
                    throw new InvalidOperationException("Seed directory must be empty.");
                Directory.CreateDirectory(downloads);
                var prefs = new VesperPreferences { DefaultFolder = downloads, CloseToTray = false, WatchClipboard = false };
                if (SettingsStore.Save(prefs) is { } error) throw new IOException(error);
                int count = command == "--seed-populated" ? 250 : 0;
                using (var engine = EngineHost.Start(prefs))
                {
                    if (engine.Snapshots().Count != 0) throw new InvalidOperationException("Fixture must be empty.");
                    for (int i = 0; i < count; i++)
                    {
                        var added = engine.Add(new AddRequest($"https://example.com/fixture-{i:D4}.bin",
                            FileName: $"fixture-{i:D4}.bin", StartNow: false, InitiallyPaused: true));
                        if (!added.Ok) throw new InvalidOperationException(added.Message);
                    }
                    if (engine.Snapshots().Count != count || engine.Snapshots().Any(j => j.State != JobState.Paused))
                        throw new InvalidOperationException("Unexpected startup fixture state.");
                }
                File.WriteAllText(marker, count == 0 ? "VESPER startup fixture v1" : "VESPER startup fixture v1 populated");
                return 0;
            }
            bool visualTray = command is "--visual-tray" or "--visual-tray-dark";
            bool attribution = command is "--idle-attribution-dark" or "--idle-attribution-release-dark" or "--idle-attribution-cold-dark";
            bool coldHidden = command == "--idle-attribution-cold-dark";
            bool releaseBuffer = command == "--idle-attribution-release-dark";
            if ((!visualTray && !attribution && command is not ("--measure" or "--measure-parallel" or "--soak" or "--tray-soak" or "--tray-soak-dark" or "--manual")) || !File.Exists(marker))
                throw new InvalidOperationException("Expected a seeded fixture.");
            int expectedCount = File.ReadAllText(marker) switch
            {
                "VESPER startup fixture v1" => 0,
                "VESPER startup fixture v1 populated" => 250,
                _ => throw new InvalidOperationException("Unrecognized fixture.")
            };
            Directory.CreateDirectory(downloads);
            using var process = Process.GetCurrentProcess();
            double elapsedAtEntry = (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds
                - Stopwatch.GetElapsedTime(entered).TotalMilliseconds;
            double Ms() => Stopwatch.GetElapsedTime(entered).TotalMilliseconds;
            ApplicationConfiguration.Initialize();
            var preferences = SettingsStore.Load();
            if (SettingsStore.LoadWarning is not null) throw new InvalidOperationException(SettingsStore.LoadWarning);
            preferences.DefaultFolder = downloads;
            bool traySoak = visualTray || attribution || command is "--tray-soak" or "--tray-soak-dark";
            if (command.EndsWith("-dark", StringComparison.Ordinal)) preferences.Theme = ThemeChoice.Dark;
            if (command == "--visual-tray") preferences.Theme = ThemeChoice.Light;
            preferences.CloseToTray = traySoak;
            preferences.WatchClipboard = false;
            VesperMessageBox.StartupPalette = UiKit.Palette(preferences);
            VesperWindowChrome.ApplyNativeColors(VesperMessageBox.StartupPalette);
            double settingsMs = Ms();
            double engineMs = 0;
            DownloadEngine StartEngine()
            {
                var value = EngineHost.Start(preferences);
                engineMs = Ms();
                if (value.Snapshots().Count != expectedCount || value.RecoveredFromCorruptDatabase)
                {
                    value.Dispose();
                    throw new InvalidOperationException("Expected a healthy fixture with the seeded number of downloads.");
                }
                return value;
            }
            string pipe = "vesper-startup-qa-" + Guid.NewGuid().ToString("N");
            bool soak = command == "--soak";
            bool parallel = command != "--measure";
            using var downloadEngine = parallel ? null : StartEngine();
            using var form = parallel
                ? Form1.StartWithEngine(preferences, coldHidden, StartEngine, bridgeName: pipe)
                : new Form1(preferences, downloadEngine, false, bridgeName: pipe);
            if (soak)
            {
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-10000, -10000);
                form.ShowInTaskbar = false;
            }
            if (command == "--manual")
            {
                form.Text += " — Native AOT test";
                // Real Form1 and engine, isolated data and bridge; no production registration.
                Application.Run(form);
                return 0;
            }
            double constructionMs = Ms();
            double shownMs = -1;
            form.Shown += (_, _) => shownMs = Ms();
            bool measured = false;
            int result = 1;
            EventHandler? idle = null;
            idle = async (_, _) =>
            {
                if (measured || (!coldHidden && (shownMs < 0 || !form.Visible))) return;
                measured = true;
                Application.Idle -= idle;
                try
                {
                    form.Update();
                    double paintMs = Ms();
                    // A real pipe response, not simply the existence of a window handle.
                    await CheckBridgeAsync(pipe);
                    double readyMs = Ms();
                    process.Refresh();
                    Console.WriteLine(JsonSerializer.Serialize(new StartupMetrics(elapsedAtEntry, settingsMs, engineMs, constructionMs, shownMs, paintMs,
                        readyMs, elapsedAtEntry + readyMs, process.PrivateMemorySize64, process.WorkingSet64), StartupProbeJson.Default.StartupMetrics));
                    if (soak)
                    {
                        // Exercise the real message loop and bridge during two minutes of retention,
                        // with no forced collection or access to the daily profile.
                        var started = Stopwatch.StartNew();
                        TimeSpan cpu = process.TotalProcessorTime;
                        for (int i = 0; i <= 24; i++)
                        {
                            if (i != 0) await Task.Delay(TimeSpan.FromSeconds(5));
                            await CheckBridgeAsync(pipe);
                            form.Update();
                            process.Refresh();
                            Console.WriteLine($"DESKTOP_SOAK sample={i} elapsedMs={started.Elapsed.TotalMilliseconds:F0} private={process.PrivateMemorySize64} workingSet={process.WorkingSet64} handles={process.HandleCount} gdi={GetGuiResources(process.Handle, 0)} user={GetGuiResources(process.Handle, 1)} cpuMs={(process.TotalProcessorTime - cpu).TotalMilliseconds:F0}");
                        }
                        Console.WriteLine("DESKTOP_SOAK verified=true");
                    }
                    if (traySoak)
                    {
                        // Unlike the historical off-screen soak, exercise actual
                        // close-to-tray and leave the bridge quiet between checks.
                        await MeasureTrayAsync(form, process, pipe, visualTray, attribution, coldHidden, releaseBuffer);
                    }
                    result = 0;
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); }
                finally
                {
                    if (traySoak) form.SetupExitResponseWritten();
                    else form.Close();
                }
            };
            Application.Idle += idle;
            try { Application.Run(form); }
            finally { Application.Idle -= idle; }
            return result;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static async Task MeasureTrayAsync(Form1 form, Process process, string pipe,
        bool visualTray, bool attribution, bool coldHidden, bool releaseBuffer)
    {
        void Sample(string phase, int sample, Stopwatch elapsed, TimeSpan cpu)
        {
            process.Refresh();
            var counters = new ProcessMemoryCountersEx2
            {
                Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<ProcessMemoryCountersEx2>()
            };
            bool hasPrivateWorkingSet = K32GetProcessMemoryInfo(process.Handle, ref counters, counters.Size);
            string privateWorkingSet = hasPrivateWorkingSet ? counters.PrivateWorkingSetSize.ToString() : "unavailable";
            if (attribution)
            {
                var gc = GC.GetGCMemoryInfo();
                Console.WriteLine($"IDLE_ATTR phase={phase} sample={sample} managedEstimate={GC.GetTotalMemory(false)} gcCommittedAtLastCollection={gc.TotalCommittedBytes} gcHeapAtLastCollection={gc.HeapSizeBytes} gen0={GC.CollectionCount(0)} gen1={GC.CollectionCount(1)} gen2={GC.CollectionCount(2)}");
            }
            Console.WriteLine($"TRAY_SAMPLE phase={phase} sample={sample} pid={process.Id} visible={form.Visible} elapsedMs={elapsed.Elapsed.TotalMilliseconds:F0} privateCommit={process.PrivateMemorySize64} workingSet={process.WorkingSet64} privateWorkingSet={privateWorkingSet} handles={process.HandleCount} gdi={GetGuiResources(process.Handle, 0)} user={GetGuiResources(process.Handle, 1)} cpuMs={(process.TotalProcessorTime - cpu).TotalMilliseconds:F0}");
        }

        var elapsed = Stopwatch.StartNew();
        TimeSpan cpu = process.TotalProcessorTime;
        if (visualTray || (attribution && !coldHidden)) await Task.Delay(900);
        Sample(coldHidden ? "cold-hidden" : "visible", 0, elapsed, cpu);
        if (!coldHidden) form.Close();
        if (form.Visible || form.IsDisposed) throw new InvalidOperationException("Close-to-tray did not hide the live desktop.");
        await CheckBridgeAsync(pipe);
        elapsed.Restart();
        cpu = process.TotalProcessorTime;
        int lastSample = visualTray ? 3 : 24;
        for (int i = 0; i <= lastSample; i++)
        {
            if (i != 0) await Task.Delay(TimeSpan.FromSeconds(visualTray || attribution ? 1 : 5));
            if (attribution && i == 12 && releaseBuffer)
            {
                // This is a probe-only experiment: retire the shared GDI backing
                // buffer while hidden, without forcing GC or trimming working set.
                BufferedGraphicsManager.Current.Invalidate();
                Console.WriteLine("IDLE_ATTR bufferInvalidated=true sample=12");
            }
            if (form.Visible || form.IsDisposed) throw new InvalidOperationException("Desktop left the tray during measurement.");
            Sample("hidden", i, elapsed, cpu);
        }
        await CheckBridgeAsync(pipe);

        for (int i = 0; i < 5; i++)
        {
            var wake = Stopwatch.StartNew();
            form.ShowFromTray();
            form.Update();
            double update = wake.Elapsed.TotalMilliseconds;
            if (!form.Visible || form.WindowState == FormWindowState.Minimized)
                throw new InvalidOperationException("Tray wake failed.");
            await CheckBridgeAsync(pipe);
            Console.WriteLine($"TRAY_WAKE cycle={i} uiUpdateMs={update:F2} bridgeReadyMs={wake.Elapsed.TotalMilliseconds:F2}");
            if (visualTray) await Task.Delay(900);
            form.Close();
            if (form.Visible || form.IsDisposed) throw new InvalidOperationException("Repeated close-to-tray failed.");
            await Task.Delay(visualTray ? 750 : 250);
        }
        Console.WriteLine("TRAY_SOAK verified=true");
    }

    // Windows 11 22H2 (September 2023 cumulative update) or newer.
    // If the kernel does not support EX2, report unavailable rather than
    // relabeling total working set or private commit as private working set.
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        internal uint Size, PageFaultCount;
        internal nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage,
            PrivateUsage, PrivateWorkingSetSize;
        internal ulong SharedCommitUsage;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(nint process, ref ProcessMemoryCountersEx2 counters, uint size);

    private static async Task CheckBridgeAsync(string pipe)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(timeout.Token);
        await BridgeProtocol.WriteFrameAsync(client, JsonSerializer.Serialize(new StartupHello(BridgeProtocol.Version, "startup-qa-hello", "hello"), StartupProbeJson.Default.StartupHello), timeout.Token);
        string? reply = await BridgeProtocol.ReadFrameAsync(client, timeout.Token);
        using var json = JsonDocument.Parse(reply ?? throw new IOException("Missing bridge response."));
        if (!json.RootElement.GetProperty("ok").GetBoolean())
            throw new IOException("Bridge did not accept hello.");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetGuiResources(nint process, uint flags);
}

internal sealed record StartupHello(int V, string Id, string Type);
internal sealed record StartupMetrics(double EntryMs, double SettingsMs, double EngineMs, double ConstructionMs,
    double ShownMs, double PaintMs, double ReadyMs, double WallReadyMs, long PrivateBytes, long WorkingSetBytes);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StartupHello))]
[JsonSerializable(typeof(StartupMetrics))]
internal partial class StartupProbeJson : JsonSerializerContext { }
