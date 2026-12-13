using System.Runtime.InteropServices;

namespace VESPER;

// Keep the real Windows caption buttons; request its dark treatment when VESPER is dark.
internal static class VesperWindowChrome
{
    private const int ShowMinimizedWithoutActivation = 7;
    private const uint ShowWindowMessage = 0x0018;
    private const uint FlashTray = 2;
    private const int DwmCloakAttribute = 13;
    private const uint RedrawAllChildren = 0x0080;
    private const uint RedrawUpdateNow = 0x0100;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    private static extern int ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern int IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int FlashWindowEx(ref FlashInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int RedrawWindow(IntPtr window, IntPtr updateRect, IntPtr updateRegion, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetUpdateRect(IntPtr window, out NativeRect rect, int erase);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int GdiFlush();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmFlush();

    internal static void ShowMinimized(Form window)
    {
        // WinForms uses an activating show command for minimized windows.
        ShowWindow(window.Handle, ShowMinimizedWithoutActivation);
        // A minimized show can skip WM_SHOWWINDOW. Keep WinForms visibility in sync.
        if (!window.Visible && IsWindowVisible(window.Handle) != 0)
            SendMessageW(window.Handle, ShowWindowMessage, new IntPtr(1), IntPtr.Zero);
    }

    internal static void FlashTaskbar(Form window)
    {
        if (!window.IsHandleCreated || GetForegroundWindow() == window.Handle) return;
        var flash = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = window.Handle, Flags = FlashTray, Count = 3
        };
        FlashWindowEx(ref flash);
    }

    public static void ApplyNativeColors(VesperPalette palette)
    {
        if (System.ComponentModel.LicenseManager.UsageMode != System.ComponentModel.LicenseUsageMode.Designtime)
            Application.SetColorMode(palette.IsDark && !palette.HighContrast ? SystemColorMode.Dark : SystemColorMode.Classic);
    }

    public static void Brand(Form window)
    {
        try
        {
            var icon = new Icon(UiKit.Asset("VESPER-Illustrated.ico"));
            window.Icon = icon;
            window.Disposed += (_, _) => icon.Dispose();
        }
        catch (IOException) { }
        catch (ArgumentException) { }
    }

    internal static bool TrySetCloaked(Form window, bool cloaked)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || window.IsDisposed || !window.IsHandleCreated) return false;
        try
        {
            int value = cloaked ? 1 : 0;
            return DwmSetWindowAttribute(window.Handle, DwmCloakAttribute, ref value, sizeof(int)) >= 0;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    private static bool HasPendingPaint(Control control)
    {
        if (control.IsDisposed || !control.Visible) return false;
        if (control.IsHandleCreated && GetUpdateRect(control.Handle, out _, 0) != 0) return true;
        foreach (Control child in control.Controls)
            if (HasPendingPaint(child)) return true;
        return false;
    }

    private static void PaintSynchronously(Form window)
    {
        if (window.IsDisposed || !window.IsHandleCreated || !window.Visible) return;
        for (int pass = 0; pass < 3; pass++)
        {
            RedrawWindow(window.Handle, IntPtr.Zero, IntPtr.Zero, RedrawUpdateNow | RedrawAllChildren);
            if (!HasPendingPaint(window)) break;
        }
        GdiFlush();
    }

    private static void TryFlushDwm()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        try { _ = DwmFlush(); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    // Conceal a hidden or minimized window from DWM composition while WinForms
    // shows, activates, and synchronously paints its full child HWND hierarchy.
    // This prevents DWM from compositing an unpainted redirection surface on tray restore.
    internal static void RevealPainted(Form window, Action showAndActivate)
    {
        bool needsReveal = !window.Visible || window.WindowState == FormWindowState.Minimized;
        if (!needsReveal)
        {
            showAndActivate();
            return;
        }

        if (!window.IsHandleCreated) _ = window.Handle;
        bool cloaked = TrySetCloaked(window, true);
        try
        {
            showAndActivate();
            PaintSynchronously(window);
            if (cloaked) TryFlushDwm();
        }
        finally
        {
            if (cloaked) TrySetCloaked(window, false);
        }
    }

    public static void Apply(Form window, VesperPalette palette)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || !window.IsHandleCreated) return;
        try
        {
            int enabled = palette.IsDark && !palette.HighContrast ? 1 : 0;
            DwmSetWindowAttribute(window.Handle, 20, ref enabled, sizeof(int));
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                int background = palette.Botanical ? ColorTranslator.ToWin32(palette.Back) : -1;
                int text = palette.Botanical ? ColorTranslator.ToWin32(palette.Text) : -1;
                DwmSetWindowAttribute(window.Handle, 35, ref background, sizeof(int)); // DWMWA_CAPTION_COLOR
                DwmSetWindowAttribute(window.Handle, 36, ref text, sizeof(int)); // DWMWA_TEXT_COLOR
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }
}

// Opt in to the WinForms theme before the native scrollbars are created.
internal sealed class VesperScrollPanel : Panel
{
    protected override CreateParams CreateParams
    {
        get
        {
            SetStyle(ControlStyles.ApplyThemingImplicitly, true);
            return base.CreateParams;
        }
    }
}
