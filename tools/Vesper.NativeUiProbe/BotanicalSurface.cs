using System.Runtime.InteropServices;
using Vesper.Engine;

namespace Vesper.NativeUiProbe;

// Representative rendering experiment only: native row drawing, actual
// botanical assets and colors, stock edit/button semantics. No WinForms,
// System.Drawing.Common, embedded browser or new runtime dependency.
internal sealed unsafe class BotanicalSurface : IDisposable
{
    private readonly uint _background, _text, _muted, _secondary, _green, _border, _selection;
    private readonly nint _backgroundBrush, _titleFont, _bodyFont, _boldFont;
    private nuint _token;
    private nint _butterfly, _branch, _footer, _grain;
    private NativeBitmap? _nativeButterfly, _nativeBranch, _nativeFooter, _nativeGrain;
    private bool _disposed;

    internal BotanicalSurface(bool dark, bool dib)
    {
        _background = Color(dark ? 0x222A23u : 0xFCF8F0u);
        _text = Color(dark ? 0xF3EDDFu : 0x262E22u);
        _muted = Color(dark ? 0xB9C4B3u : 0x646557u);
        _secondary = Color(dark ? 0x29332Au : 0xF0EDE1u);
        _green = Color(dark ? 0xA7BE91u : 0x3C5736u);
        _border = Color(dark ? 0x4E5D4Bu : 0xCDC5B3u);
        _selection = Color(dark ? 0x39463Au : 0xE5E8D9u);
        try
        {
            _backgroundBrush = CreateSolidBrush(_background);
            _titleFont = Font("Cambria", -30, 400);
            _bodyFont = Font("Segoe UI", -13, 400);
            _boldFont = Font("Segoe UI", -13, 600);
            if (dib)
            {
                _nativeButterfly = new NativeBitmap("butterfly");
                _nativeBranch = new NativeBitmap("header");
                _nativeFooter = new NativeBitmap(dark ? "footer-dark-baked" : "footer-light-baked");
                _nativeGrain = new NativeBitmap("grain-baked");
            }
            else
            {
                StartGdiPlus();
                _butterfly = Load("butterfly.png");
                _branch = Load("header.png");
                _footer = Load(dark ? "footer-dark-baked.png" : "footer-light-baked.png");
                _grain = Load("grain-baked.png");
            }
        }
        catch { Dispose(); throw; }
    }

    internal bool Handle(nint window, uint message, nint wParam, nint lParam, JobSnapshot[] rows, out nint result)
    {
        result = 0;
        switch (message)
        {
            case 0x14: // WM_ERASEBKGND
                GetClientRect(window, out var area);
                FillRect(wParam, in area, _backgroundBrush);
                result = 1;
                return true;
            case 0x0F: // WM_PAINT
                nint dc = BeginPaint(window, out var paint);
                try { PaintHeader(window, dc); }
                finally { EndPaint(window, in paint); }
                return true;
            case 0x2C: // WM_MEASUREITEM
                var measure = (MeasureItem*)lParam;
                if (measure->ControlId != 102) return false;
                measure->Height = 44;
                result = 1;
                return true;
            case 0x2B: // WM_DRAWITEM
                var draw = (DrawItem*)lParam;
                if (draw->ControlId != 102) return false;
                PaintRow(*draw, rows);
                result = 1;
                return true;
            case 0x133: // WM_CTLCOLOREDIT
            case 0x134: // WM_CTLCOLORLISTBOX
            case 0x138: // WM_CTLCOLORSTATIC
                SetTextColor(wParam, _text);
                SetBkColor(wParam, _background);
                result = _backgroundBrush;
                return true;
            default:
                return false;
        }
    }

    private void PaintHeader(nint window, nint dc)
    {
        GetClientRect(window, out var area);
        Fill(dc, 0, 0, area.Right, area.Bottom, _background);
        if (_nativeGrain is not null)
        {
            for (int x = 0; x < area.Right; x += 128) _nativeGrain.Draw(dc, x, 0, 128, 72);
            _nativeButterfly!.DrawFit(dc, 24, 12, 57, 55);
            _nativeBranch!.DrawFit(dc, Math.Max(330, area.Right - 480), 0, 305, 75);
            _nativeFooter!.Draw(dc, 0, Math.Max(0, area.Bottom - 42), area.Right, 42);
        }
        else
        {
        Check(GdipCreateFromHDC(dc, out nint graphics));
        try
        {
            // Tile the canonical pre-baked paper grain only in the masthead.
            for (int x = 0; x < area.Right; x += 128)
                Check(GdipDrawImageRectI(graphics, _grain, x, 0, 128, 72));
            DrawFit(graphics, _butterfly, 24, 12, 57, 55);
            DrawFit(graphics, _branch, Math.Max(330, area.Right - 480), 0, 305, 75);
            Check(GdipDrawImageRectI(graphics, _footer, 0, Math.Max(0, area.Bottom - 42), area.Right, 42));
        }
        finally { GdipDeleteGraphics(graphics); }
        }
        Text(dc, "VESPER", 95, 10, 300, 41, _text, _titleFont);
        Text(dc, "D O W N L O A D   M A N A G E R", 97, 44, 390, 68, _muted, _bodyFont);
        Fill(dc, 0, 120, area.Right, 148, _secondary);
        Text(dc, "Name", 48, 120, 450, 148, _green, _boldFont);
        Text(dc, "Activity", 504, 120, 700, 148, _green, _boldFont);
        Text(dc, "Size", 828, 120, 920, 148, _green, _boldFont);
    }

    private void PaintRow(DrawItem item, JobSnapshot[] rows)
    {
        if (item.ItemId >= rows.Length) return;
        var row = rows[item.ItemId];
        var r = item.Bounds;
        bool selected = (item.State & 1) != 0;
        Fill(item.Dc, r.Left, r.Top, r.Right, r.Bottom, selected ? _selection : _background);
        int left = r.Left + 12, top = r.Top;
        Text(item.Dc, row.FileName, left + 12, top + 2, Math.Min(r.Right, left + 460), top + 24, _text, _boldFont);
        Text(item.Dc, string.IsNullOrEmpty(row.ContentType) ? "File" : row.ContentType,
            left + 12, top + 21, Math.Min(r.Right, left + 460), top + 41, _muted, _bodyFont);
        Text(item.Dc, row.State.ToString(), left + 468, top, r.Right, top + 44, _green, _bodyFont);
        Text(item.Dc, row.TotalBytes is long bytes ? $"{bytes / 1048576d:0.##} MiB" : "—",
            left + 794, top, r.Right - 6, top + 44, _muted, _bodyFont);
        Fill(item.Dc, r.Left, r.Bottom - 1, r.Right, r.Bottom, _border);
        if ((item.State & 0x10) != 0) DrawFocusRect(item.Dc, in r);
    }

    private static void DrawFit(nint graphics, nint image, int x, int y, int width, int height)
    {
        Check(GdipGetImageWidth(image, out uint iw)); Check(GdipGetImageHeight(image, out uint ih));
        if (iw == 0 || ih == 0) throw new IOException("Empty artwork.");
        double scale = Math.Min((double)width / iw, (double)height / ih);
        int w = Math.Max(1, (int)Math.Round(iw * scale)), h = Math.Max(1, (int)Math.Round(ih * scale));
        Check(GdipDrawImageRectI(graphics, image, x + (width - w) / 2, y + (height - h) / 2, w, h));
    }

    private void StartGdiPlus()
    {
        if (_token != 0) return;
        var input = new StartupInput { Version = 1 };
        Check(GdiplusStartup(out _token, in input, 0));
    }

    internal void Capture(nint window, string path)
    {
        StartGdiPlus();
        GetClientRect(window, out var r);
        nint dc = GetDC(window);
        nint memory = CreateCompatibleDC(dc);
        nint bitmap = CreateCompatibleBitmap(dc, r.Right, r.Bottom);
        nint previous = SelectObject(memory, bitmap);
        try
        {
            if (!PrintWindow(window, memory, 1)) throw new IOException("Native capture failed.");
            Check(GdipCreateBitmapFromHBITMAP(bitmap, 0, out nint image));
            try
            {
                Guid png = new("557cf406-1a04-11d3-9a73-0000f81ef32e");
                Check(GdipSaveImageToFile(image, path, in png, 0));
            }
            finally { GdipDisposeImage(image); }
        }
        finally
        {
            SelectObject(memory, previous);
            DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(window, dc);
        }
    }

    private static nint Load(string name)
    {
        Check(GdipLoadImageFromFile(Path.Combine(AppContext.BaseDirectory, "Assets", "Botanical", name), out nint image));
        return image;
    }
    private static uint Color(uint rgb) => ((rgb & 0xff) << 16) | (rgb & 0xff00) | ((rgb >> 16) & 0xff);
    private static nint Font(string face, int height, int weight)
    {
        nint font = CreateFontW(height, 0, 0, 0, weight, 0, 0, 0, 1, 0, 0, 5, 0, face);
        return font != 0 ? font : throw new IOException("Font creation failed.");
    }
    private static void Check(int status)
    {
        if (status != 0) throw new IOException($"GDI+ status {status}.");
    }
    private static void Fill(nint dc, int left, int top, int right, int bottom, uint color)
    {
        nint brush = CreateSolidBrush(color);
        if (brush == 0) throw new IOException("Brush creation failed.");
        try { var r = new Rect(left, top, right, bottom); FillRect(dc, in r, brush); }
        finally { DeleteObject(brush); }
    }
    private static void Text(nint dc, string text, int l, int t, int r, int b, uint color, nint font)
    {
        if (r <= l || b <= t) return;
        var bounds = new Rect(l, t, r, b);
        nint old = SelectObject(dc, font);
        try
        {
            SetBkMode(dc, 1);
            SetTextColor(dc, color);
            DrawTextW(dc, text, text.Length, ref bounds, 0x4 | 0x20 | 0x800 | 0x8000);
        }
        finally { SelectObject(dc, old); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _nativeButterfly?.Dispose(); _nativeBranch?.Dispose(); _nativeFooter?.Dispose(); _nativeGrain?.Dispose();
        foreach (nint image in new[] { _butterfly, _branch, _footer, _grain })
            if (image != 0) GdipDisposeImage(image);
        if (_token != 0) GdiplusShutdown(_token);
        foreach (nint handle in new[] { _backgroundBrush, _titleFont, _bodyFont, _boldFont })
            if (handle != 0) DeleteObject(handle);
    }

    [StructLayout(LayoutKind.Sequential)] private struct StartupInput { public uint Version; public nint DebugCallback; public int SuppressBackgroundThread, SuppressExternalCodecs; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect(int left, int top, int right, int bottom) { public int Left = left, Top = top, Right = right, Bottom = bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Paint { public nint Dc; public int Erase; public Rect Rect; public int Restore, IncUpdate; public fixed byte Reserved[32]; }
    [StructLayout(LayoutKind.Sequential)] private struct MeasureItem { public uint ControlType, ControlId, ItemId, Width, Height; public nuint Data; }
    [StructLayout(LayoutKind.Sequential)] private struct DrawItem { public uint ControlType, ControlId, ItemId, Action, State; public nint Window, Dc; public Rect Bounds; public nuint Data; }

    [DllImport("gdiplus", ExactSpelling = true)] private static extern int GdiplusStartup(out nuint token, in StartupInput input, nint output);
    [DllImport("gdiplus", ExactSpelling = true)] private static extern void GdiplusShutdown(nuint token);
    [DllImport("gdiplus", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GdipLoadImageFromFile(string path, out nint image);
    [DllImport("gdiplus", ExactSpelling = true)] private static extern int GdipDisposeImage(nint image);
    [DllImport("gdiplus", ExactSpelling = true)] private static extern int GdipCreateFromHDC(nint dc, out nint graphics);
    [DllImport("gdiplus", ExactSpelling = true)] private static extern int GdipDeleteGraphics(nint graphics);
    [DllImport("gdiplus", ExactSpelling = true)] private static extern int GdipDrawImageRectI(nint graphics, nint image, int x, int y, int w, int h);
    [DllImport("gdiplus", ExactSpelling = true)] private static extern int GdipGetImageWidth(nint image, out uint width);
    [DllImport("gdiplus", ExactSpelling = true)] private static extern int GdipGetImageHeight(nint image, out uint height);
    [DllImport("gdiplus", ExactSpelling = true)] private static extern int GdipCreateBitmapFromHBITMAP(nint bitmap, nint palette, out nint image);
    [DllImport("gdiplus", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GdipSaveImageToFile(nint image, string path, in Guid encoder, nint parameters);
    [DllImport("user32", ExactSpelling = true)] private static extern nint BeginPaint(nint window, out Paint paint);
    [DllImport("user32", ExactSpelling = true)] private static extern bool EndPaint(nint window, in Paint paint);
    [DllImport("user32", ExactSpelling = true)] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32", ExactSpelling = true)] private static extern int FillRect(nint dc, in Rect rect, nint brush);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int DrawTextW(nint dc, string text, int count, ref Rect rect, uint format);
    [DllImport("user32", ExactSpelling = true)] private static extern bool DrawFocusRect(nint dc, in Rect rect);
    [DllImport("user32", ExactSpelling = true)] private static extern nint GetDC(nint window);
    [DllImport("user32", ExactSpelling = true)] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("user32", ExactSpelling = true)] private static extern bool PrintWindow(nint window, nint dc, uint flags);
    [DllImport("gdi32", ExactSpelling = true)] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32", ExactSpelling = true)] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32", ExactSpelling = true)] private static extern nint SelectObject(nint dc, nint handle);
    [DllImport("gdi32", ExactSpelling = true)] private static extern int SetBkMode(nint dc, int mode);
    [DllImport("gdi32", ExactSpelling = true)] private static extern uint SetTextColor(nint dc, uint color);
    [DllImport("gdi32", ExactSpelling = true)] private static extern uint SetBkColor(nint dc, uint color);
    [DllImport("gdi32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint CreateFontW(int height, int width, int esc, int orientation, int weight, uint italic, uint underline, uint strike, uint charset, uint precision, uint clip, uint quality, uint pitch, string face);
    [DllImport("gdi32", ExactSpelling = true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32", ExactSpelling = true)] private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32", ExactSpelling = true)] private static extern bool DeleteDC(nint dc);
}
