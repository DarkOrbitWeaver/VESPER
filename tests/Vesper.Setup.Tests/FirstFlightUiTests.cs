using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using VESPER;

namespace Vesper.Setup.Tests;

public sealed class FirstFlightUiTests
{
    public sealed class SetupQaTheoryAttribute : TheoryAttribute
    {
        public SetupQaTheoryAttribute()
        {
            if (Environment.GetEnvironmentVariable("VESPER_SETUP_QA") is not { Length: > 0 })
                Skip = "Set VESPER_SETUP_QA to capture the visible setup window.";
        }
    }

    [Fact]
    public void StalledPaintsStillAdvanceThroughEveryIntroScene()
    {
        double frame = -1;
        double[] cuts = [0, .16, .34, .56, .74, .91, 1.14, 1.35, 1.53, 3.30, 3.41, 4.58, 5.10];
        foreach (double cut in cuts)
        {
            frame = FirstFlightCanvas.NextFrame(frame, 10);
            Assert.Equal(cut, frame, 3);
        }
        Assert.Equal(10, FirstFlightCanvas.NextFrame(frame, 10));
    }

    [Fact]
    public void SlowInstallKeepsTheIntroVisibleUntilSetupCompletes() => OnSta(() =>
    {
        var paths = new InstallPaths(Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath());
        using var finish = new ManualResetEventSlim();
        using var window = new SetupWindow(SetupMode.Install, paths, VesperPalette.BotanicalDark, (progress, ct) =>
        {
            progress.Report(new("Verifying setup payload", 1, 2));
            if (!finish.Wait(TimeSpan.FromSeconds(10), ct)) throw new TimeoutException("Setup fixture timed out.");
        });
        window.StartPosition = FormStartPosition.Manual;
        window.Location = new Point(-window.Width - 80, -window.Height - 80);
        window.Show();
        Task install = window.RunAttemptAsync();
        FirstFlightCanvas canvas = window.Controls.OfType<FirstFlightCanvas>().Single();

        try
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.Elapsed.TotalSeconds < FirstFlightCanvas.Duration + .25)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }
            Assert.True(canvas.Playing);
            Assert.False(install.IsCompleted);
            AssertIntroControls(window);
        }
        finally { finish.Set(); }

        var reveal = Stopwatch.StartNew();
        while (canvas.Playing && reveal.Elapsed < TimeSpan.FromSeconds(3))
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Assert.False(canvas.Playing);
        Assert.True(install.IsCompletedSuccessfully);
        Assert.Contains(window.Controls.OfType<Label>(), label => label.Visible && label.Text == "Installation complete");
    }, TimeSpan.FromSeconds(12));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeFramesKeepThePublisherRimAndClearTheLastButterflies(bool dark) => OnSta(() =>
    {
        VesperPalette palette = dark ? VesperPalette.BotanicalDark : VesperPalette.BotanicalLight;
        using var canvas = new FirstFlightCanvas(palette);
        using var image = new Bitmap(800, 484);
        using var graphics = Graphics.FromImage(image);
        string theme = dark ? "dark" : "light";
        canvas.Render(graphics, image.Size, null);
        Save(image, "first-flight-" + theme);
        Save(image, "first-flight-" + theme + "-vesper-welcome");

        const double flightStart = FirstFlightCanvas.FlightStart;
        foreach ((string name, double time) in new (string, double)[]
        {
            ("logo-flash-first", .05),
            ("logo-flash-last", flightStart - .10),
            ("butterfly-swarm", flightStart + .02),
            ("publisher-approach", flightStart + 1.07),
            ("publisher-foreground", flightStart + 1.96),
            ("publisher-clearing", flightStart + 2.37),
            ("publisher-wordmark", flightStart + 3.22),
            ("transition", flightStart + 3.71),
        })
        {
            canvas.Render(graphics, image.Size, time);
            Save(image, $"first-flight-{theme}-{name}");
        }

        canvas.Render(graphics, image.Size, flightStart + 3.22);
        Color band = image.GetPixel(400, 199);
        Color disk = image.GetPixel(400, 175);
        Assert.True(band.GetBrightness() > disk.GetBrightness() + .3f, $"Rim {band}, disk {disk}");
        Save(image, "publisher-" + theme);
        canvas.Render(graphics, image.Size, FirstFlightCanvas.PublisherStart - .01);
        Assert.True(HasArtwork(image, palette.Back), "Butterflies should still be in flight when the publisher reveal begins.");
        canvas.Render(graphics, image.Size, FirstFlightCanvas.Duration);
        Assert.False(HasArtwork(image, palette.Back), "The last butterflies should clear before setup returns.");
        Save(image, "first-flight-" + theme + "-blank-transition");
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FastInstallOutcomeDoesNotDelayOrCutTheIntro(bool success) => OnSta(() =>
    {
        var paths = new InstallPaths(Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath());
        using var window = new SetupWindow(SetupMode.Install, paths, VesperPalette.BotanicalDark, (progress, _) =>
        {
            progress.Report(new("Verifying…", 1, 2));
            if (!success) throw new IOException("The test package is damaged.");
        });
        window.Show();
        Assert.Contains(window.Controls.OfType<Label>(), label => label.Text == "For this Windows account only.");
        var stopwatch = Stopwatch.StartNew();
        Task install = window.RunAttemptAsync();
        while (!install.IsCompleted && stopwatch.Elapsed < TimeSpan.FromSeconds(3))
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Assert.True(install.IsCompleted, "The installation outcome was delayed by the intro.");
        install.GetAwaiter().GetResult();
        FirstFlightCanvas canvas = window.Controls.OfType<FirstFlightCanvas>().Single();
        if (success)
        {
            Assert.True(canvas.Playing, "A fast successful install cut off the First Flight sequence.");
            VesperButton skip = AssertIntroControls(window);
            skip.PerformClick();
            Assert.False(canvas.Playing);
            Assert.Equal("Open VESPER", Assert.IsType<VesperButton>(window.AcceptButton).Text);
            Assert.Contains(window.Controls.OfType<VesperButton>(), button => button.Visible && button.Text == "Extension files");
            Assert.Contains(window.Controls.OfType<Label>(), label => label.Visible && label.Text == "Installation complete");
        }
        else
        {
            Assert.False(canvas.Playing, "A failed install should reveal its error immediately.");
            Assert.Contains(window.Controls.OfType<Label>(), label => label.Visible && label.Text == "The test package is damaged.");
        }
    });

    [SetupQaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void VisibleSetupWindowCanBeCapturedDuringAndAfterTheIntro(bool dark)
    {
        string folder = Environment.GetEnvironmentVariable("VESPER_SETUP_QA") ?? throw new InvalidOperationException("Missing QA folder.");

        Directory.CreateDirectory(folder);
        string theme = dark ? "dark" : "light";
        OnSta(() =>
        {
            var paths = new InstallPaths(Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath());
            VesperPalette palette = dark ? VesperPalette.BotanicalDark : VesperPalette.BotanicalLight;
            using var window = new SetupWindow(SetupMode.Install, paths, palette,
                (progress, _) => progress.Report(new("Verifying setup payload", 1, 1)));
            FirstFlightCanvas canvas = window.Controls.OfType<FirstFlightCanvas>().Single();
            using var captureTimer = new System.Windows.Forms.Timer { Interval = 25 };
            var introClock = new Stopwatch();
            bool installCompleted = false;
            bool introCaptured = false;
            bool publisherCaptured = false;
            Exception? failure = null;

            captureTimer.Tick += (_, _) =>
            {
                try
                {
                    if (introClock.Elapsed > TimeSpan.FromSeconds(9))
                        throw new TimeoutException("The setup intro did not finish within nine seconds.");

                    if (!installCompleted) return;
                    if (canvas.Playing) AssertIntroControls(window);
                    if (!introCaptured && introClock.Elapsed.TotalSeconds >= FirstFlightCanvas.FlightStart + .92)
                    {
                        Assert.True(canvas.Playing, "The completed install did not keep the intro visible.");
                        VesperButton skipButton = Assert.IsType<VesperButton>(window.AcceptButton);
                        Assert.True(window.Controls.GetChildIndex(canvas) > window.Controls.GetChildIndex(skipButton));
                        SaveVisibleWindow(window, Path.Combine(folder, $"setup-window-{theme}-fast-complete-intro.png"));
                        introCaptured = true;
                    }

                    if (!publisherCaptured && introClock.Elapsed.TotalSeconds >= FirstFlightCanvas.FlightStart + 3.22)
                    {
                        Assert.True(canvas.Playing, "The publisher reveal ended before its screenshot was captured.");
                        SaveVisibleWindow(window, Path.Combine(folder, $"setup-window-{theme}-publisher-reveal.png"));
                        publisherCaptured = true;
                    }

                    if (!introCaptured || !publisherCaptured || canvas.Playing) return;
                    Label completeLabel = window.Controls.OfType<Label>().Single(label => label.Text == "Installation complete");
                    VesperButton completedAction = Assert.IsType<VesperButton>(window.AcceptButton);
                    Assert.Equal("Open VESPER", completedAction.Text);
                    Assert.True(completedAction.Visible);
                    Assert.Contains(window.Controls.OfType<VesperButton>(), button => button.Visible && button.Text == "Extension files");
                    Assert.True(completeLabel.Visible, "The completion status should be visible after the intro.");
                    Assert.True(window.Controls.GetChildIndex(canvas) > window.Controls.GetChildIndex(completeLabel));
                    window.Refresh();
                    completedAction.Refresh();
                    SaveVisibleWindow(window, Path.Combine(folder, $"setup-window-{theme}-post-intro-completion.png"));
                    captureTimer.Stop();
                    window.Close();
                }
                catch (Exception ex)
                {
                    failure = ex;
                    captureTimer.Stop();
                    window.Close();
                }
            };

            window.Shown += (_, _) =>
            {
                introClock.Start();
                captureTimer.Start();
                _ = CompleteInstallAsync();
            };

            async Task CompleteInstallAsync()
            {
                try
                {
                    await window.RunAttemptAsync();
                    installCompleted = true;
                }
                catch (Exception ex)
                {
                    failure = ex;
                    window.Close();
                }
            }

            Application.Run(window);
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            Assert.True(introCaptured && publisherCaptured, "The intro and publisher screenshots were not both captured.");
        }, TimeSpan.FromSeconds(15));
    }

    [SetupQaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void BrowserHelperConfirmationUsesAnOwnedWindowsDialog(bool accept) => OnSta(() =>
    {
        var paths = new InstallPaths(Path.GetTempPath(), Path.GetTempPath(), Path.GetTempPath());
        SetupWindow? window = null;
        bool? answer = null;
        using var owner = new SetupWindow(SetupMode.Repair, paths, VesperPalette.BotanicalDark, (_, ct) =>
        {
            answer = window!.ConfirmCloseBrowserHelper(ct);
            ct.ThrowIfCancellationRequested();
        });
        window = owner;
        owner.StartPosition = FormStartPosition.Manual;
        owner.Location = new Point(-owner.Width - 80, -owner.Height - 80);
        owner.Show();
        bool handled = false;
        Exception? failure = null;
        var clock = Stopwatch.StartNew();
        using var timer = new System.Windows.Forms.Timer { Interval = 50 };
        timer.Tick += (_, _) =>
        {
            IntPtr dialog = GetWindow(owner.Handle, 6); // GW_ENABLEDPOPUP
            if (dialog == IntPtr.Zero || dialog == owner.Handle || GetWindow(dialog, 4) != owner.Handle) return;
            if (handled)
            {
                if (clock.Elapsed.TotalSeconds > 5) PostMessage(dialog, 0x10, IntPtr.Zero, IntPtr.Zero);
                return;
            }
            IntPtr no = GetDlgItem(dialog, 7), yes = GetDlgItem(dialog, 6);
            if (no == IntPtr.Zero || yes == IntPtr.Zero) return;
            handled = true;
            try
            {
                Assert.Equal(7L, SendMessage(dialog, 0x400, IntPtr.Zero, IntPtr.Zero).ToInt64() & 0xffff);
                Assert.True(GetWindowRect(dialog, out WindowRect rect));
                using var image = new Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top);
                using Graphics graphics = Graphics.FromImage(image);
                IntPtr dc = graphics.GetHdc();
                bool captured;
                try { captured = PrintWindow(dialog, dc, 0); }
                finally { graphics.ReleaseHdc(dc); }
                Assert.True(captured);
                Save(image, accept ? "setup-helper-confirm-yes" : "setup-helper-confirm-no");
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                // Send the button notification only to this test window's dialog.
                bool proceed = accept && failure is null;
                PostMessage(dialog, 0x111, new IntPtr(proceed ? 6 : 7), proceed ? yes : no);
            }
        };
        timer.Start();
        Task install = owner.RunAttemptAsync();
        while (!install.IsCompleted && clock.Elapsed.TotalSeconds < 8)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        timer.Stop();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        Assert.True(handled && install.IsCompleted, "The helper confirmation did not finish.");
        install.GetAwaiter().GetResult();
        Assert.Equal(accept, answer);
        Assert.Contains(owner.Controls.OfType<Label>(), label => label.Visible
            && label.Text == (accept ? "Installation complete" : "Setup canceled."));
    }, TimeSpan.FromSeconds(12));

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr handle, uint command);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDlgItem(IntPtr dialog, int id);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr handle, out WindowRect rect);

    private static VesperButton AssertIntroControls(SetupWindow window)
    {
        VesperButton visible = Assert.Single(window.Controls.OfType<VesperButton>(), button => button.Visible);
        Assert.Equal("Skip intro", visible.Text);
        Assert.Same(visible, window.AcceptButton);
        Assert.DoesNotContain(window.Controls.OfType<Label>(), label => label.Visible);
        return visible;
    }

    private static bool HasArtwork(Bitmap image, Color background)
    {
        for (int y = 0; y < image.Height; y += 7)
            for (int x = 0; x < image.Width; x += 7)
                if (image.GetPixel(x, y).ToArgb() != background.ToArgb()) return true;
        return false;
    }

    private static void Save(Bitmap image, string name)
    {
        if (Environment.GetEnvironmentVariable("VESPER_SETUP_QA") is not { Length: > 0 } folder) return;
        Directory.CreateDirectory(folder);
        image.Save(Path.Combine(folder, name + ".png"), ImageFormat.Png);
    }

    private static void SaveVisibleWindow(Form window, string path)
    {
        using var image = new Bitmap(window.Width, window.Height);
        using Graphics graphics = Graphics.FromImage(image);
        IntPtr hdc = graphics.GetHdc();
        bool captured;
        try { captured = PrintWindow(window.Handle, hdc, 0); }
        finally { graphics.ReleaseHdc(hdc); }
        Assert.True(captured, "Windows could not capture the visible setup window.");
        image.Save(path, ImageFormat.Png);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr handle, IntPtr deviceContext, uint flags);

    private static void OnSta(Action action, TimeSpan? timeout = null)
    {
        ExceptionDispatchInfo? error = null;
        var ui = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        Assert.True(ui.Join(timeout ?? TimeSpan.FromSeconds(8)), "The setup UI did not finish.");
        error?.Throw();
    }
}
