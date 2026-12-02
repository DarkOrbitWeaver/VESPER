using System.IO.Pipes;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using Vesper.Engine;

namespace VESPER;

internal static class Program
{
    internal static string InstanceMutexName => (OperatingSystem.IsWindows() ? @"Local\" : "") +
        BridgePipe.NameForCurrentUser("VESPER.SingleInstance");
    internal static string ShowEventName => @"Local\" + BridgePipe.NameForCurrentUser("VESPER.Show");
    private static string ShowPipeName => BridgePipe.NameForCurrentUser("VESPER.Show");

    internal static bool IsSetupLaunch(string[] args) => OperatingSystem.IsLinux()
        && (args.Contains("--install", StringComparer.Ordinal) || Path.GetFileName(Environment.ProcessPath) == "VESPER-Setup");

    [STAThread]
    public static int Main(string[] args)
    {
        bool installer = IsSetupLaunch(args);
        bool preview = args.Contains("--ui-preview", StringComparer.OrdinalIgnoreCase);
        bool background = args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        using var windowsSignal = !preview && OperatingSystem.IsWindows()
            ? new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName) : null;
        using var instance = preview ? null : new Mutex(false, installer ? InstanceMutexName + ".Setup" : InstanceMutexName);
        if (instance is not null && !Own(instance))
        {
            if (!background && !installer)
            {
                if (windowsSignal is not null) windowsSignal.Set();
                else SignalExistingInstance();
            }
            return 0;
        }

        using var stop = new CancellationTokenSource();
        App.ActivationSignal = windowsSignal;
        App.ActivationPipe = ShowPipeName;
        App.ActivationStop = stop.Token;
        try
        {
            var builder = AppBuilder.Configure<App>().UseSkia();
#if VESPER_WIN32
            builder.UseWin32();
#else
            builder.UseX11().With(new X11PlatformOptions { RenderingMode = [X11RenderingMode.Software] });
#endif
            return builder.StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        finally
        {
            stop.Cancel();
            instance?.ReleaseMutex();
        }
    }

    internal static bool Own(Mutex instance)
    {
        try { return instance.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", ShowPipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(3000);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("VESPER could not activate the existing window: " + ex.Message);
        }
    }
}

internal sealed partial class App : Application
{
    internal static EventWaitHandle? ActivationSignal;
    internal static string? ActivationPipe;
    internal static CancellationToken ActivationStop;
    private MainWindow? _window;
    private RegisteredWaitHandle? _activationWait;
    private static readonly Uri IconUri = new("avares://VESPER/Assets/VESPER-Illustrated.ico");

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        string[] args = desktop.Args ?? [];
        bool preview = args.Contains("--ui-preview", StringComparer.OrdinalIgnoreCase);
        bool background = args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        var preferences = preview ? new VesperPreferences() : SettingsStore.Load();
        ApplyAppearance(preferences);
        ActualThemeVariantChanged += (_, _) => ApplyPalette(preferences);
        if (PlatformSettings is { } settings)
            settings.ColorValuesChanged += (_, _) => Dispatcher.UIThread.Post(() => ApplyPalette(preferences));

        if (OperatingSystem.IsLinux() && Program.IsSetupLaunch(args))
        {
            desktop.MainWindow = new LinuxSetupWindow(preferences, () => desktop.Shutdown());
            base.OnFrameworkInitializationCompleted();
            return;
        }

        try
        {
            DownloadEngine? engine = preview ? null : EngineHost.Start(preferences);
            try
            {
                _window = new MainWindow(desktop, preferences, engine);
            }
            catch
            {
                engine?.Dispose();
                throw;
            }
            desktop.MainWindow = _window;
            // The lifetime shows MainWindow automatically. Keep browser-triggered launches off screen until a review needs it.
            if (background) desktop.MainWindow = null;
            desktop.Exit += (_, _) =>
            {
                _activationWait?.Unregister(null);
                _window.Release();
            };
            if (preview) _window.ConfigurePreview(args);
            else
            {
                ListenForActivation(ActivationSignal, ActivationPipe!, ActivationStop);
                Dispatcher.UIThread.Post(() =>
                {
                    if (SettingsStore.LoadWarning is { } warning) _window.Notify("VESPER settings", warning);
                    if (engine?.RecoveredFromCorruptDatabase == true)
                        _window.Notify("VESPER recovered", "The damaged database was kept as " +
                            Path.GetFileName(engine.CorruptDatabaseBackup) +
                            ". Partial downloads with recovery records appear under Needs attention.");
                });
                if (NativeHostSetup.HostPresent && (NativeHostSetup.IsInstalledApp || NativeHostSetup.HasDevelopmentRegistration))
                    _ = Task.Run(() => NativeHostSetup.Register());
            }
        }
        catch (Exception ex) when (ex is StoreTooNewException or CryptographicException or SqliteException or IOException or UnauthorizedAccessException)
        {
            var owner = new Window { Title = "VESPER cannot start", Width = 520, Height = 260, Icon = Icon() };
            var panel = new StackPanel { Spacing = 16, Margin = new Thickness(24) };
            panel.Children.Add(Dialogs.Text(ex switch
            {
                StoreTooNewException => ex.Message + "\nInstall the newer VESPER or restore a database backup.",
                CryptographicException => "VESPER could not read protected download data. Open VESPER with the account that created it or restore a known-good backup.\n" + ex.Message,
                _ => "VESPER could not open its download database.\n" + ex.Message
            }));
            panel.Children.Add(Dialogs.Button("Close", () => owner.Close(), true));
            owner.Content = panel;
            owner.Closed += (_, _) => desktop.Shutdown(1);
            desktop.MainWindow = owner;
        }
        base.OnFrameworkInitializationCompleted();
    }

    internal static WindowIcon Icon() => new(Avalonia.Platform.AssetLoader.Open(IconUri));

    internal static void ApplyAppearance(VesperPreferences preferences)
    {
        if (Current is not App app) return;
        app.RequestedThemeVariant = preferences.Theme switch
        {
            ThemeChoice.Dark => ThemeVariant.Dark,
            ThemeChoice.Light => ThemeVariant.Light,
            _ => ThemeVariant.Default
        };
        app.ApplyPalette(preferences);
    }

    private void ApplyPalette(VesperPreferences preferences)
    {
        bool dark = ActualThemeVariant == ThemeVariant.Dark;
        bool highContrast = PlatformSettings?.GetColorValues().ContrastPreference == Avalonia.Platform.ColorContrastPreference.High;
        string[] palette = (preferences.Botanical, dark) switch
        {
            (true, true) => ["#1D251E", "#222A23", "#29332A", "#4E5D4B", "#F3EDDF", "#B9C4B3", "#416244", "#365539", "#A7BE91", "#E4B96E", "#F2A299"],
            (true, false) => ["#FAF6ED", "#FCF8F0", "#F0EDE1", "#CDC5B3", "#262E22", "#646557", "#3C5736", "#2F482B", "#62784C", "#8B5C17", "#A53C34"],
            (false, true) => ["#171D19", "#1E2520", "#1B231D", "#38453C", "#DCE3D8", "#A3B3A5", "#84B68A", "#A5CFA8", "#75887A", "#DBAE61", "#DC847B"],
            _ => ["#F8F9F6", "#FFFFFF", "#F2F4EF", "#D9DED6", "#313934", "#68746B", "#3D694B", "#28533A", "#819888", "#A9741C", "#B25247"]
        };
        if (highContrast)
            palette = dark
                ? ["#000000", "#000000", "#161616", "#FFFFFF", "#FFFFFF", "#FFFFFF", "#315743", "#365539", "#FFFFFF", "#FFFF00", "#FFAFB3"]
                : ["#FFFFFF", "#FFFFFF", "#EFEFEF", "#000000", "#000000", "#000000", "#173E28", "#10271A", "#000000", "#593900", "#A90000"];

        string[] names = ["Back", "Surface", "Secondary", "Border", "Ink", "Muted", "Green", "GreenHover", "MutedGreen", "Amber", "Red"];
        Color[] colors = palette.Select(Color.Parse).ToArray();
        for (int i = 0; i < names.Length; i++)
        {
            string key = "Vesper" + names[i];
            if (Resources.TryGetValue(key, out object? resource) && resource is SolidColorBrush brush)
                brush.Color = colors[i];
            else
                Resources[key] = new SolidColorBrush(colors[i]);
        }
        var (_, surface, secondary, border, ink, _, green, hover, mutedGreen) =
            (colors[0], colors[1], colors[2], colors[3], colors[4], colors[5], colors[6], colors[7], colors[8]);
        Resources["VesperDivider"] = new SolidColorBrush(preferences.Botanical && !highContrast ? Mix(surface, border, .45) : border);
        Resources["VesperButtonFace"] = new SolidColorBrush(highContrast ? surface : Mix(surface, secondary, .32));
        Resources["VesperSelection"] = new SolidColorBrush(preferences.Botanical && !highContrast
            ? Mix(surface, mutedGreen, dark ? .17 : .16) : secondary);
        Resources["VesperAudio"] = new SolidColorBrush(highContrast ? ink : Color.Parse(dark ? "#C1AECF" : "#735885"));
        Resources["VesperLink"] = new SolidColorBrush(highContrast ? ink : Color.Parse(dark ? "#99C2DD" : "#2B5B82"));
        Resources["VesperActionInk"] = new SolidColorBrush(dark && !preferences.Botanical && !highContrast
            ? Color.Parse("#19271B") : Color.Parse("#FFFBF0"));
        Resources["VesperProgressTrack"] = new SolidColorBrush(dark ? Color.Parse("#435241") : border);
        Resources["VesperProgressGreen"] = new SolidColorBrush(dark ? Color.Parse("#B1DC61") : green);
        Resources["VesperProgressAmber"] = new SolidColorBrush(dark ? Color.Parse("#F0C678") : colors[9]);
        Resources["VesperProgressRed"] = new SolidColorBrush(dark ? Color.Parse("#F99D94") : colors[10]);
        Resources["VesperPrimaryFace"] = PrimaryFace(green, preferences.Botanical && !highContrast);
        Resources["VesperPrimaryHoverFace"] = PrimaryFace(hover, preferences.Botanical && !highContrast);
        Resources["VesperButtonHighlight"] = new SolidColorBrush(Color.FromArgb(highContrast ? (byte)0 : dark ? (byte)25 : (byte)100, 255, 255, 255));
        Resources["VesperUIFont"] = new FontFamily("Segoe UI, Lato, Noto Sans");
        Resources["VesperHeadingFont"] = new FontFamily(OperatingSystem.IsWindows() ? "Georgia" : "Liberation Serif");
        Resources["VesperBotanical"] = preferences.Botanical && !highContrast;
    }

    internal static IBrush PaletteBrush(string key) =>
        Current?.Resources.TryGetValue(key, out object? resource) == true && resource is IBrush brush ? brush : Brushes.Gray;

    internal static bool ShowsBotanicalArt => Current?.Resources["VesperBotanical"] is true;

    private static IBrush PrimaryFace(Color fill, bool botanical)
    {
        if (!botanical) return new SolidColorBrush(fill);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = [new GradientStop(Mix(fill, Colors.White, .075), 0), new GradientStop(fill, 1)]
        };
    }

    internal static Color Mix(Color from, Color to, double amount) => Color.FromRgb(
        (byte)Math.Round(from.R + (to.R - from.R) * amount),
        (byte)Math.Round(from.G + (to.G - from.G) * amount),
        (byte)Math.Round(from.B + (to.B - from.B) * amount));

    internal void ListenForActivation(EventWaitHandle? signal, string pipe, CancellationToken stop)
    {
        if (signal is not null)
            _activationWait = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => _window?.RequestShow(), null, Timeout.Infinite, false);
        else
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                    {
                        using var server = new NamedPipeServerStream(pipe, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                        await server.WaitForConnectionAsync(stop);
                        // Connecting is the entire activation request. No client can occupy the listener waiting on input.
                        _window?.RequestShow();
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Console.Error.WriteLine("VESPER could not listen for activation: " + ex.Message); }
            }, stop);
    }
}
