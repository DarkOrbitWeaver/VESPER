using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace VESPER;

internal enum Glyph
{
    None, Plus, Gear, Search, More, Audio, Video, Disc, Archive, Book, File, Check, Warning, Info, Link,
    Pause, Folder, Download, Close, ChevronDown, Play, Refresh, Clock, RemoveList, Storage, Quality,
    Layers, Sort, Activity, Shield, Gauge, Minimize, Maximize, Restore, Clipboard, Pencil, Trash, Crown, Leaf, QueueAdd, Circle, ChevronRight
}

internal sealed class VesperGlyph : Control
{
    private static readonly Geometry?[] Shapes = new Geometry?[Enum.GetValues<Glyph>().Length];
    public static readonly StyledProperty<Glyph> SymbolProperty =
        AvaloniaProperty.Register<VesperGlyph, Glyph>(nameof(Symbol));
    public static readonly StyledProperty<IBrush?> InkProperty =
        AvaloniaProperty.Register<VesperGlyph, IBrush?>(nameof(Ink));

    static VesperGlyph() => AffectsRender<VesperGlyph>(SymbolProperty, InkProperty);

    public VesperGlyph()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
    }

    public Glyph Symbol { get => GetValue(SymbolProperty); set => SetValue(SymbolProperty, value); }
    public IBrush? Ink { get => GetValue(InkProperty); set => SetValue(InkProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (Symbol == Glyph.None || Ink is not { } ink) return;
        double size = Math.Min(Bounds.Width, Bounds.Height);
        if (size < 4) return;
        var placement = Matrix.CreateScale(size / 24, size / 24) *
                        Matrix.CreateTranslation((Bounds.Width - size) / 2, (Bounds.Height - size) / 2);
        using var transform = context.PushTransform(placement);
        if (Symbol == Glyph.More)
        {
            for (int dot = 0; dot < 3; dot++) context.DrawEllipse(ink, null, new Point(12, 6 + dot * 6), 1.65, 1.65);
            return;
        }
        var pen = new Pen(ink, 1.75, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        Geometry shape = Shapes[(int)Symbol] ??= Geometry.Parse(Shape(Symbol));
        context.DrawGeometry(null, pen, shape);
    }

    private static string Shape(Glyph glyph) => glyph switch
    {
        Glyph.Plus => "M12 5V19 M5 12H19",
        Glyph.Search => "M17 10.5 A6.5 6.5 0 1 1 4 10.5 A6.5 6.5 0 1 1 17 10.5 M15.5 15.5L21 21",
        Glyph.Gear => "M10 2H14L15 5 18 6 21 5 23 8 21 11V13L23 16 21 19 18 18 15 19 14 22H10L9 19 6 18 3 19 1 16 3 13V11L1 8 3 5 6 6 9 5Z M15 12A3 3 0 1 0 9 12A3 3 0 1 0 15 12",
        Glyph.File => "M6 2H15L20 7V22H6Z M15 2V7H20",
        Glyph.Book => "M6 3H15L19 7V21H6Z M14.5 3V7.5H19 M9 12H16 M9 16H16",
        Glyph.Archive => "M5 4H19V20H5Z M10 4V20 M10 6H12.5 M10 9.4H12.5 M10 12.8H12.5 M10 16.2H12.5",
        Glyph.Audio => "M10 17V6L19 4V15 M10 18A3 2 0 1 0 4 18A3 2 0 1 0 10 18 M19 16A3 2 0 1 0 13 16A3 2 0 1 0 19 16",
        Glyph.Video => "M3.5 5.5H20.5V18.5H3.5Z M6.5 5.5V18.5 M17.5 5.5V18.5 M10 9L15 12 10 15",
        Glyph.Disc => "M20.5 12A8.5 8.5 0 1 0 3.5 12A8.5 8.5 0 1 0 20.5 12 M15 12A3 3 0 1 0 9 12A3 3 0 1 0 15 12",
        Glyph.Check => "M4 12L10 18 20 6",
        Glyph.Warning => "M12 3L22 21H2Z M12 9V14 M12 17V17.5",
        Glyph.Info => "M21 12A9 9 0 1 0 3 12A9 9 0 1 0 21 12 M12 11V17 M12 8V7.5",
        Glyph.Link => "M10 14L14 10 M8 10L5 13A4 4 0 1 0 11 19L14 16 M10 8L13 5A4 4 0 1 1 19 11L16 14",
        Glyph.Pause => "M7 5V19 M17 5V19",
        Glyph.Folder => "M2 7H9L11 9H22V20H2Z",
        Glyph.Download => "M12 3V16 M7 11L12 16 17 11 M4 20H20",
        Glyph.Close => "M5 5L19 19 M19 5L5 19",
        Glyph.ChevronRight => "M9 5L16 12L9 19",
        Glyph.ChevronDown => "M6 9L12 15 18 9",
        Glyph.Play => "M8 4L19 12 8 20Z",
        Glyph.Refresh => "M20 9A8 8 0 1 0 20 15 M20 3V9H14",
        Glyph.Clock => "M21 12A9 9 0 1 0 3 12A9 9 0 1 0 21 12 M12 6V12L16 14",
        Glyph.RemoveList => "M4 6H17 M4 12H14 M4 18H12 M16 17H22",
        Glyph.Storage => "M20 6A8 3 0 1 0 4 6A8 3 0 1 0 20 6 M4 6V18A8 3 0 0 0 20 18V6 M4 12A8 3 0 0 0 20 12",
        Glyph.Quality => "M3 4H21V17H3Z M8 21H16 M12 17V21",
        Glyph.Layers => "M2 8L12 3 22 8 12 13Z M2 12L12 17 22 12 M2 16L12 21 22 16",
        Glyph.Sort => "M7 20V4L3 8 M7 4L11 8 M17 4V20L13 16 M17 20L21 16",
        Glyph.Activity => "M2 12H6L9 5 13 19 16 11H22",
        Glyph.Shield => "M12 2L20 5V12Q20 17 12 22Q4 17 4 12V5Z M8 12L11 15 16 9",
        Glyph.Gauge => "M3 17A9 9 0 0 1 21 17 M12 16L17 10",
        Glyph.Minimize => "M5 13H19",
        Glyph.Maximize => "M5 5H19V19H5Z",
        Glyph.Clipboard => "M8 5H5V22H19V5H16 M8 3H16V8H8Z",
        Glyph.Pencil => "M4 15L15.5 3.5Q17 2 18.5 3.5L20.5 5.5Q22 7 20.5 8.5L9 20 3 21Z M14 5L19 10",
        Glyph.Trash => "M4 6H20 M7 6L8 21H16L17 6 M9 6V3H15V6 M10 10V17 M14 10V17",
        Glyph.Crown => "M3 6L7 10 12 4 17 10 21 6 19 16H5Z M5 19H19",
        Glyph.Leaf => "M3 20Q1 5 21 3Q21 22 3 20Z M3 20L16 9",
        Glyph.QueueAdd => "M3 6H20 M3 11H16 M3 16H12 M16 17H22 M19 14V20",
        Glyph.Circle => "M20 12A8 8 0 1 0 4 12A8 8 0 1 0 20 12",
        Glyph.Restore => "M7 7V4H20V17H17 M4 7H17V20H4Z",
        _ => "M6 2H15L20 7V22H6Z M15 2V7H20"
    };

    internal static Glyph ForFile(string kind) => kind switch
    {
        "Audio" => Glyph.Audio, "Video" => Glyph.Video, "Archive" => Glyph.Archive, "Disc image" => Glyph.Disc,
        "eBook" => Glyph.Book, "Document" => Glyph.Book, "Media" => Glyph.Layers, _ => Glyph.File
    };

    internal static VesperGlyph Create(Glyph symbol, double size, string brush = "VesperMutedGreen")
    {
        var view = new VesperGlyph { Symbol = symbol, Width = size, Height = size };
        view[!InkProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(brush);
        return view;
    }
}
