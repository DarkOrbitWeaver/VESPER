using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace VESPER;

internal sealed class ClipRangeControl : Control
{
    private double _duration;
    private double _start;
    private double _end;
    private bool _startActive = true;
    private bool _dragging;

    internal event EventHandler? RangeChanged;

    internal double StartSeconds => _start;
    internal double EndSeconds => _end;

    internal ClipRangeControl()
    {
        Height = 30;
        MinWidth = 220;
        Focusable = true;
        AutomationProperties.SetName(this, "Trim range");
        ToolTip.SetTip(this, "Drag a handle. Left and Right move it by one second; Up and Down switch handles. Hold Shift to move by ten seconds.");
    }

    internal void SetDuration(double seconds)
    {
        _duration = Math.Clamp(seconds, 0, ClipSelection.LongestSeconds);
        _start = Math.Clamp(_start, 0, _duration);
        _end = Math.Clamp(_end, _start, _duration);
        InvalidateVisual();
    }

    internal void SetRange(double start, double end)
    {
        _start = Math.Clamp(start, 0, _duration);
        _end = Math.Clamp(end, _start, _duration);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        IBrush trackBrush = ResourceBrush("VesperBorder", Brushes.Gray);
        IBrush selectedBrush = ResourceBrush("VesperGreen", Brushes.SeaGreen);
        IBrush surfaceBrush = ResourceBrush("VesperSurface", Brushes.White);
        double handle = 16;
        double trackLeft = handle / 2 + 1;
        double trackWidth = Math.Max(1, width - handle - 2);
        double middle = height / 2;
        double thickness = 4;
        double startX = ClipSelection.PixelAt(_start, (int)trackLeft, (int)trackWidth, _duration);
        double endX = ClipSelection.PixelAt(_end, (int)trackLeft, (int)trackWidth, _duration);

        context.DrawRectangle(trackBrush, null,
            new Rect(trackLeft, middle - thickness / 2, trackWidth, thickness), thickness / 2, thickness / 2);
        context.DrawRectangle(IsEnabled ? selectedBrush : trackBrush, null,
            new Rect(startX, middle - thickness / 2, Math.Max(1, endX - startX), thickness), thickness / 2, thickness / 2);
        DrawHandle(context, startX, middle, handle, surfaceBrush, IsEnabled ? selectedBrush : trackBrush, IsFocused && _startActive);
        DrawHandle(context, endX, middle, handle, surfaceBrush, IsEnabled ? selectedBrush : trackBrush, IsFocused && !_startActive);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || _duration <= 0 || !IsEnabled) return;
        Focus();
        double startX = ClipSelection.PixelAt(_start, (int)TrackLeft, (int)TrackWidth, _duration);
        double endX = ClipSelection.PixelAt(_end, (int)TrackLeft, (int)TrackWidth, _duration);
        double x = e.GetPosition(this).X;
        double toStart = Math.Abs(x - startX);
        double toEnd = Math.Abs(x - endX);
        _startActive = toStart < toEnd || Math.Abs(toStart - toEnd) < 0.5 && x < startX;
        _dragging = true;
        e.Pointer.Capture(this);
        MoveActiveHandle(SecondsAt(x));
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        MoveActiveHandle(SecondsAt(e.GetPosition(this).X));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_duration <= 0 || !IsEnabled) return;

        double current = _startActive ? _start : _end;
        double step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
        switch (e.Key)
        {
            case Key.Left: MoveActiveHandle(current - step); break;
            case Key.Right: MoveActiveHandle(current + step); break;
            case Key.Home: MoveActiveHandle(0); break;
            case Key.End: MoveActiveHandle(_duration); break;
            case Key.Up:
            case Key.Down:
                _startActive = !_startActive;
                InvalidateVisual();
                break;
            default: return;
        }
        e.Handled = true;
    }

    protected override void OnGotFocus(GotFocusEventArgs e)
    {
        base.OnGotFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostFocus(RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    private double TrackLeft => 9;
    private double TrackWidth => Math.Max(1, Bounds.Width - 18);

    private double SecondsAt(double x) => ClipSelection.SecondsAt((int)Math.Round(x),
        (int)TrackLeft, (int)TrackWidth, _duration);

    private void MoveActiveHandle(double seconds)
    {
        (double start, double end) = ClipSelection.MoveHandle(_startActive, seconds, _start, _end, _duration);
        if (start == _start && end == _end) return;
        _start = start;
        _end = end;
        InvalidateVisual();
        RangeChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void DrawHandle(DrawingContext context, double x, double y, double size,
        IBrush fill, IBrush edge, bool active)
    {
        double radius = size / 2;
        var pen = new Pen(edge, active ? 3 : 2);
        context.DrawEllipse(fill, pen, new Point(x, y), radius, radius);
        if (active) context.DrawEllipse(edge, null, new Point(x, y), radius / 3, radius / 3);
    }

    private static IBrush ResourceBrush(string name, IBrush fallback) =>
        Application.Current?.Resources[name] as IBrush ?? fallback;
}
