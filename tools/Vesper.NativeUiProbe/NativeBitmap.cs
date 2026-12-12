using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Vesper.NativeUiProbe;

// Probe-only premultiplied BGRA storage. No decoder or managed drawing engine
// on the startup path; files generated from canonical PNGs at build time.
internal sealed unsafe class NativeBitmap : IDisposable
{
    private nint _dc, _bitmap, _previous;
    internal int Width { get; }
    internal int Height { get; }

    internal NativeBitmap(string name)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "NativeArt", name + ".dib"));
        if (bytes.Length < 8) throw new InvalidDataException("Short artwork.");
        Width = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        Height = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
        if (Width is < 1 or > 4096 || Height is < 1 or > 4096 ||
            8L + 4L * Width * Height != bytes.LongLength) throw new InvalidDataException("Invalid artwork extent.");
        try
        {
            _dc = CreateCompatibleDC(0);
            if (_dc == 0) throw new IOException("Bitmap DC failed.");
            var info = new Info { Size = 40, Width = Width, Height = -Height, Planes = 1, BitCount = 32 };
            _bitmap = CreateDIBSection(_dc, in info, 0, out nint pixels, 0, 0);
            if (_bitmap == 0 || pixels == 0) throw new IOException("DIB creation failed.");
            bytes.AsSpan(8).CopyTo(new Span<byte>((void*)pixels, bytes.Length - 8));
            _previous = SelectObject(_dc, _bitmap);
            if (_previous == 0 || _previous == -1) throw new IOException("DIB selection failed.");
        }
        catch { Dispose(); throw; }
    }

    internal void Draw(nint dc, int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        if (!AlphaBlend(dc, x, y, width, height, _dc, 0, 0, Width, Height, 0x01ff0000))
            throw new IOException("Native artwork blending failed.");
    }

    internal void DrawFit(nint dc, int x, int y, int width, int height)
    {
        double scale = Math.Min((double)width / Width, (double)height / Height);
        int w = Math.Max(1, (int)Math.Round(Width * scale));
        int h = Math.Max(1, (int)Math.Round(Height * scale));
        Draw(dc, x + (width - w) / 2, y + (height - h) / 2, w, h);
    }

    public void Dispose()
    {
        if (_dc != 0 && _previous != 0 && _previous != -1) SelectObject(_dc, _previous);
        if (_bitmap != 0) DeleteObject(_bitmap);
        if (_dc != 0) DeleteDC(_dc);
        _dc = _bitmap = _previous = 0;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Info
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int Xppm, Yppm;
        public uint Colors, Important;
    }

    [DllImport("gdi32", ExactSpelling = true)] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32", ExactSpelling = true)] private static extern nint CreateDIBSection(nint dc, in Info info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32", ExactSpelling = true)] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32", ExactSpelling = true)] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32", ExactSpelling = true)] private static extern bool DeleteDC(nint dc);
    [DllImport("msimg32", ExactSpelling = true)] private static extern bool AlphaBlend(nint dest, int x, int y, int w, int h, nint src, int sx, int sy, int sw, int sh, uint blend);
}
