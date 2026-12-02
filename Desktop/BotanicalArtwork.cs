using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using SkiaSharp;

namespace VESPER;

internal enum BotanicalScene { Masthead, Dialog, Landscape }

internal sealed class BotanicalBackdrop : Control
{
    public static readonly StyledProperty<BotanicalScene> SceneProperty =
        AvaloniaProperty.Register<BotanicalBackdrop, BotanicalScene>(nameof(Scene));

    static BotanicalBackdrop() => AffectsRender<BotanicalBackdrop>(SceneProperty);

    public BotanicalScene Scene { get => GetValue(SceneProperty); set => SetValue(SceneProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (!IsVisible || Bounds.Width < 1 || Bounds.Height < 1) return;
        if (Scene == BotanicalScene.Landscape)
        {
            Bitmap landscape = BotanicalArtwork.Landscape(ActualThemeVariant == ThemeVariant.Dark);
            context.DrawImage(landscape, new Rect(Bounds.Size));
            return;
        }

        Bitmap grain = BotanicalArtwork.Grain;
        for (double y = 0; y < Bounds.Height; y += grain.Size.Height)
        for (double x = 0; x < Bounds.Width; x += grain.Size.Width)
        {
            var size = new Size(Math.Min(grain.Size.Width, Bounds.Width - x), Math.Min(grain.Size.Height, Bounds.Height - y));
            context.DrawImage(grain, new Rect(size), new Rect(new Point(x, y), size));
        }

        bool dialog = Scene == BotanicalScene.Dialog;
        double right = Bounds.Width - (dialog ? 59 : 236);
        double left = dialog ? 204 : 263;
        double width = Math.Clamp(right - left, 0, dialog ? 190 : 280);
        if (width == 0) return;
        Bitmap branch = dialog ? BotanicalArtwork.Sprig : BotanicalArtwork.Branch;
        double inset = dialog ? 4 : 3;
        double scale = Math.Min(width / branch.Size.Width, (Bounds.Height - inset * 2) / branch.Size.Height);
        if (scale <= 0) return;
        var sizeOnScreen = branch.Size * scale;
        context.DrawImage(branch, new Rect(right - sizeOnScreen.Width, (Bounds.Height - sizeOnScreen.Height) / 2,
            sizeOnScreen.Width, sizeOnScreen.Height));
    }
}

internal static class BotanicalArtwork
{
    private const string Assets = "avares://VESPER/Assets/Botanical/";
    private static readonly Lazy<Bitmap> GrainBitmap = new(CreateGrain);
    private static readonly Lazy<Bitmap> ButterflyBitmap = new(() => LoadBitmap("butterfly.png"));
    private static readonly Lazy<Bitmap> HeroBitmap = new(() => Feathered("empty-hero.png", 44, 34));
    private static readonly Lazy<Bitmap> BranchBitmap = new(() => Feathered("header.png", 12, 22));
    private static readonly Lazy<Bitmap> SprigBitmap = new(() => Feathered("sprig.png", 12, 20));
    private static readonly Lazy<Bitmap> LightLandscape = new(() => ComposeLandscape(false));
    private static readonly Lazy<Bitmap> DarkLandscape = new(() => ComposeLandscape(true));

    internal static Bitmap Grain => GrainBitmap.Value;
    internal static Bitmap Butterfly => ButterflyBitmap.Value;
    internal static Bitmap Hero => HeroBitmap.Value;
    internal static Bitmap Branch => BranchBitmap.Value;
    internal static Bitmap Sprig => SprigBitmap.Value;
    internal static Bitmap Landscape(bool dark) => (dark ? DarkLandscape : LightLandscape).Value;

    private static Bitmap LoadBitmap(string asset)
    {
        using Stream stream = AssetLoader.Open(new Uri(Assets + asset));
        return new Bitmap(stream);
    }

    private static Bitmap Feathered(string asset, int horizontal, int vertical)
    {
        using SKBitmap image = Decode(asset, horizontal, vertical);
        return Snapshot(image);
    }

    private static SKBitmap Decode(string asset, int horizontal, int vertical)
    {
        using Stream stream = AssetLoader.Open(new Uri(Assets + asset));
        using SKBitmap decoded = SKBitmap.Decode(stream) ?? throw new IOException("Cannot decode " + asset);
        var image = CanvasBitmap(decoded.Width, decoded.Height);
        using (var canvas = new SKCanvas(image)) canvas.DrawBitmap(decoded, 0, 0);
        byte[] pixels = new byte[image.ByteCount];
        Marshal.Copy(image.GetPixels(), pixels, 0, pixels.Length);
        var columns = new double[image.Width];
        for (int x = 0; x < columns.Length; x++)
            columns[x] = Fade(Math.Min(x, image.Width - 1 - x), horizontal);
        for (int y = 0; y < image.Height; y++)
        {
            double height = Fade(Math.Min(y, image.Height - 1 - y), vertical);
            for (int x = 0; x < image.Width; x++)
            {
                int at = y * image.RowBytes + x * 4;
                double alpha = columns[x] * height;
                if (alpha >= 1) continue;
                for (int component = 0; component < 4; component++)
                    pixels[at + component] = (byte)Math.Round(pixels[at + component] * alpha);
            }
        }
        Marshal.Copy(pixels, 0, image.GetPixels(), pixels.Length);
        return image;
    }

    private static double Fade(int distance, int length)
    {
        if (distance >= length) return 1;
        double ratio = (double)distance / length;
        return ratio * ratio * (3 - 2 * ratio);
    }

    private static Bitmap CreateGrain()
    {
        using SKBitmap tile = CanvasBitmap(128, 96);
        using var canvas = new SKCanvas(tile);
        using var shade = new SKPaint { Color = new SKColor(112, 90, 57, 6) };
        using var light = new SKPaint { Color = new SKColor(255, 251, 233, 9) };
        var random = new Random(1723);
        for (int point = 0; point < 3200; point++)
            canvas.DrawRect(random.Next(tile.Width), random.Next(tile.Height), 1, 1, point % 2 == 0 ? shade : light);
        return Snapshot(tile);
    }

    private static Bitmap ComposeLandscape(bool dark)
    {
        using var scene = CanvasBitmap(1440, 96);
        using var back = Decode("hills-left.png", 82, 12);
        using var front = Decode("hills.png", 62, 12);
        using var canvas = new SKCanvas(scene);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Low };
        paint.Color = SKColors.White.WithAlpha(dark ? (byte)54 : (byte)143);
        canvas.DrawBitmap(back, new SKRect(0, 10, 960, 96), paint);
        paint.Color = SKColors.White.WithAlpha(dark ? (byte)87 : (byte)189);
        canvas.DrawBitmap(front, new SKRect(460, 0, 1440, 96), paint);
        return Snapshot(scene);
    }

    private static SKBitmap CanvasBitmap(int width, int height)
    {
        var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        bitmap.Erase(SKColors.Transparent);
        return bitmap;
    }

    private static Bitmap Snapshot(SKBitmap bitmap) => new(PixelFormat.Bgra8888, AlphaFormat.Premul, bitmap.GetPixels(),
        new PixelSize(bitmap.Width, bitmap.Height), new Vector(96, 96), bitmap.RowBytes);
}
