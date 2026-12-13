using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace VESPER;

// Used for the few surfaces that paint their own decoration or border.
// Ordinary layout panels do not need a separate backing bitmap.
public class VesperPanel : Panel
{
    // This callback draws only the panel's surface. A child can sample its part
    // without invoking WinForms transparent painting or drawing any other HWND.
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal Action<Graphics, Rectangle>? Decoration { get; set; }

    // Opt in only for the main window's expensive, opaque artwork surfaces.
    // Dialogs and ordinary layout panels keep their original paint path.
    private bool _cacheDecoration;
    private Bitmap? _decorationBitmap;
    private int _decorationDpi;
    private Color _decorationColor;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    internal bool CacheDecoration
    {
        get => _cacheDecoration;
        set
        {
            if (_cacheDecoration == value) return;
            _cacheDecoration = value;
            InvalidateDecoration();
        }
    }

    internal void InvalidateDecoration()
    {
        _decorationBitmap?.Dispose();
        _decorationBitmap = null;
        Invalidate(true);
    }

    internal Bitmap? PrepareDecoration()
    {
        Size size = ClientSize;
        if (!_cacheDecoration || Decoration is null || BackColor.A != 255 ||
            size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height > 4_000_000)
            return null;
        int dpi = DeviceDpi;
        if (_decorationBitmap is { } current && current.Size == size &&
            _decorationDpi == dpi && _decorationColor == BackColor)
            return current;

        var next = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        try
        {
            next.SetResolution(dpi, dpi);
            using var graphics = Graphics.FromImage(next);
            graphics.Clear(BackColor);
            Decoration(graphics, new Rectangle(Point.Empty, size));
        }
        catch
        {
            next.Dispose();
            throw;
        }
        _decorationBitmap?.Dispose();
        _decorationBitmap = next;
        _decorationDpi = dpi;
        _decorationColor = BackColor;
        return next;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _decorationBitmap?.Dispose();
            _decorationBitmap = null;
        }
        base.Dispose(disposing);
    }

    public VesperPanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (PrepareDecoration() is { } bitmap)
        {
            e.Graphics.DrawImageUnscaled(bitmap, 0, 0);
            return;
        }
        base.OnPaintBackground(e);
        Decoration?.Invoke(e.Graphics, e.ClipRectangle);
    }

    internal static void PaintBackdrop(Control child, PaintEventArgs e)
    {
        using (var fill = new SolidBrush(child.Parent?.BackColor ?? child.BackColor))
            e.Graphics.FillRectangle(fill, e.ClipRectangle);
        if (child.Parent is not VesperPanel { Decoration: { } draw } panel) return;

        Rectangle clip = e.ClipRectangle;
        clip.Offset(child.Location);
        GraphicsState saved = e.Graphics.Save();
        try
        {
            e.Graphics.TranslateTransform(-child.Left, -child.Top);
            e.Graphics.SetClip(clip, CombineMode.Intersect);
            if (panel.PrepareDecoration() is { } bitmap)
                e.Graphics.DrawImageUnscaled(bitmap, 0, 0);
            else
                draw(e.Graphics, clip);
        }
        finally { e.Graphics.Restore(saved); }
    }
}

// Native descendant composition is deliberately limited to the main artwork
// strips. Do not apply it to the download grid or the top-level form.
internal sealed class VesperCompositedPanel : VesperPanel
{
    protected override CreateParams CreateParams
    {
        get
        {
            const int WS_EX_COMPOSITED = 0x02000000;
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= WS_EX_COMPOSITED;
            return parameters;
        }
    }
}

internal sealed class VesperSurfaceLabel : Label
{
    public VesperSurfaceLabel() => SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    protected override void OnPaintBackground(PaintEventArgs e) => VesperPanel.PaintBackdrop(this, e);
}

internal sealed class VesperSurfacePicture : PictureBox
{
    public VesperSurfacePicture() => SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    protected override void OnPaintBackground(PaintEventArgs e) => VesperPanel.PaintBackdrop(this, e);
}
