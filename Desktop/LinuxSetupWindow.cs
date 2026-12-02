using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using static VESPER.Dialogs;

namespace VESPER;

[SupportedOSPlatform("linux")]
internal sealed class LinuxSetupWindow : VesperDialog
{
    private readonly string _package;
    private readonly string _dataHome;
    private readonly string _destination;
    private readonly bool _animate;
    private readonly SetupFlight _flight = new();
    private readonly StackPanel _ready = new() { Spacing = 9 };
    private readonly StackPanel _finish = new() { Spacing = 8, IsVisible = false };
    private readonly TextBlock _status = Text("", true);
    private readonly CheckBox _connect = new() { Content = "Connect the browser helper", IsChecked = true };
    private readonly Button _install;
    private readonly Button _skip;
    private readonly Button _cancel;
    private readonly Button _launch;
    private CancellationTokenSource? _installation;

    internal LinuxSetupWindow(VesperPreferences preferences, Action shutdown, string? package = null, string? dataHome = null)
        : base("VESPER Setup", 640, 560, Glyph.Download, "VESPER  /  Setup")
    {
        Icon = App.Icon();
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _package = package ?? AppContext.BaseDirectory;
        _dataHome = dataHome ?? LinuxInstall.DataHome;
        _destination = LinuxInstall.AppDirectory(_dataHome);
        _animate = App.ShowsBotanicalArt && preferences.Motion != MotionChoice.Off;

        var art = new Grid { Height = App.ShowsBotanicalArt ? 154 : 52, ClipToBounds = true };
        var landscape = new BotanicalBackdrop
        {
            Scene = BotanicalScene.Landscape, Height = 53, VerticalAlignment = VerticalAlignment.Bottom,
            IsVisible = App.ShowsBotanicalArt, IsHitTestVisible = false
        };
        art.Children.Add(landscape);
        if (App.ShowsBotanicalArt) art.Children.Add(_flight);
        var brand = Heading("VESPER");
        brand.FontSize = 39;
        brand.HorizontalAlignment = HorizontalAlignment.Center;
        brand.VerticalAlignment = VerticalAlignment.Center;
        brand.IsHitTestVisible = false;
        art.Children.Add(brand);
        Body.Children.Add(art);

        bool updating = File.Exists(Path.Combine(_destination, "VESPER"));
        _ready.Children.Add(Heading(updating ? "Update VESPER" : "Install VESPER"));
        _ready.Children.Add(Text("Add VESPER to your applications menu for this account.", true));
        _ready.Children.Add(new TextBox { IsReadOnly = true, Text = _destination, Height = 34 });
        _ready.Children.Add(_connect);
        _ready.Children.Add(Text("The browser extension is included. Setup will show you where to load it.", true));
        Body.Children.Add(_ready);

        string extension = Path.Combine(_destination, "extension");
        _finish.Children.Add(Heading("VESPER is ready"));
        _finish.Children.Add(Text("Open your browser’s Extensions page, turn on Developer mode, and choose Load unpacked. Select this folder."));
        var path = new TextBox { IsReadOnly = true, Text = extension, Height = 34 };
        AutomationProperties.SetName(path, "Installed extension folder");
        _finish.Children.Add(path);
        _finish.Children.Add(Row(
            WithIcon(Button("Open extension folder", () => TryOpen(() => DesktopPlatform.OpenPath(extension))), Glyph.Folder),
            WithIcon(AsyncButton("Copy folder path", async () =>
            {
                if (Clipboard is { } clipboard)
                {
                    await clipboard.SetTextAsync(extension);
                    ToolTip.SetTip(path, "Copied");
                    path.SelectAll();
                    path.Focus();
                }
            }), Glyph.Clipboard)));
        Body.Children.Add(_finish);
        Body.Children.Add(_status);

        _skip = Button("Skip intro", () => _flight.Stop());
        _skip.IsVisible = false;
        _flight.Ended += () => _skip.IsVisible = false;
        _cancel = Button("Cancel", () =>
        {
            if (_installation is { } active) active.Cancel();
            else Close();
        });
        _install = WithIcon(Button(updating ? "Install update" : "Install VESPER", () => _ = InstallAsync(), true), Glyph.Download);
        _launch = WithIcon(Button("Open VESPER", () => TryOpen(() =>
        {
            using var app = Process.Start(new ProcessStartInfo(Path.Combine(_destination, "VESPER")) { WorkingDirectory = _destination });
            Close();
        }), true), Glyph.Play);
        _launch.IsVisible = false;
        Footer.Children.Add(_skip);
        Footer.Children.Add(_cancel);
        Footer.Children.Add(_install);
        Footer.Children.Add(_launch);
        Closing += (_, e) =>
        {
            if (_installation is not { } active) return;
            e.Cancel = true;
            active.Cancel();
        };
        Closed += (_, _) =>
        {
            _flight.Stop();
            shutdown();
        };
    }

    private async Task InstallAsync()
    {
        if (_installation is not null) return;
        string helper = Path.Combine(_destination, "vesper-host");
        bool connect = _connect.IsChecked == true;
        bool replace = false;
        if (connect && NativeHostSetup.LinuxRegistrationStatus(helper) == NativeHostRegistrationStatus.AnotherCopyRegistered)
        {
            replace = await Confirm(this, "Switch browser connection",
                "Your browser helper currently points to another copy of VESPER. Switch it to this installation?",
                "Switch connection");
            connect = replace;
        }
        if (!IsVisible) return;

        using var cancellation = new CancellationTokenSource();
        _installation = cancellation;
        _install.IsEnabled = _connect.IsEnabled = false;
        _status.Text = "Installing VESPER…";
        if (_animate)
        {
            _skip.IsVisible = true;
            _flight.Play();
        }

        try
        {
            string? browserError = await Task.Run(() =>
            {
                LinuxInstall.Install(_package, _dataHome, cancellation.Token);
                return connect ? NativeHostSetup.ConnectInstalledLinuxHost(helper, replace) : null;
            });
            _ready.IsVisible = _install.IsVisible = false;
            _finish.IsVisible = _launch.IsVisible = true;
            _cancel.Content = "Close";
            _status.Text = browserError is not null
                ? "Browser helper: " + browserError + "\nYou can connect it in VESPER Settings → Browser."
                : connect ? "Browser helper connected. Load the extension to finish."
                : "To connect your browser later, open VESPER Settings → Browser.";
        }
        catch (OperationCanceledException) { _status.Text = "Installation cancelled."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            _status.Text = ex.Message;
        }
        finally
        {
            _installation = null;
            _install.IsEnabled = _connect.IsEnabled = true;
        }
    }

    private void TryOpen(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        { _status.Text = ex.Message; }
    }

    private sealed class SetupFlight : Control
    {
        private readonly Stopwatch _clock = new();
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1000d / 30) };

        internal event Action? Ended;

        internal SetupFlight()
        {
            IsHitTestVisible = false;
            _timer.Tick += (_, _) =>
            {
                if (_clock.Elapsed.TotalSeconds >= 1.65) Stop();
                else InvalidateVisual();
            };
        }

        internal void Play()
        {
            _clock.Restart();
            _timer.Start();
            InvalidateVisual();
        }

        internal void Stop()
        {
            _timer.Stop();
            _clock.Reset();
            InvalidateVisual();
            Ended?.Invoke();
        }

        public override void Render(DrawingContext context)
        {
            var sprite = BotanicalArtwork.Butterfly;
            if (!_clock.IsRunning)
            {
                Draw(Bounds.Width * .25, 47, 74, 1);
                Draw(Bounds.Width * .75, 67, 46, 1);
                return;
            }

            double time = _clock.Elapsed.TotalSeconds;
            for (int index = 0; index < 3; index++)
            {
                double fraction = Math.Clamp(time / (1.35 + index * .12), 0, 1);
                double x = Bounds.Width * (-.10 + 1.23 * fraction) - index * 30;
                double y = 43 + index * 16 - 21 * Math.Sin(fraction * Math.PI * 2 + index * .45);
                double wings = .45 + .55 * Math.Abs(Math.Cos(time * 21 + index));
                Draw(x, y, 74 - index * 14, wings);
            }

            void Draw(double x, double y, double width, double wings)
            {
                double height = width * sprite.Size.Height / sprite.Size.Width;
                context.DrawImage(sprite, new Rect(x - width * wings / 2, y - height / 2, width * wings, height));
            }
        }
    }
}
