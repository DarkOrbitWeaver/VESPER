using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Vesper.Engine;

// One bounded, owned wire frame. The dedicated body-copy lane can validate
// and forward the same bytes rather than allocating UTF-16 copies at both ends.
internal sealed class BridgeUtf8Frame : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private byte[]? _buffer;
    private readonly int _length;
    private BridgeUtf8Frame(byte[] buffer, int length) { _buffer = buffer; _length = length; }
    internal ReadOnlyMemory<byte> Json => (_buffer ?? throw new ObjectDisposedException(nameof(BridgeUtf8Frame)))
        .AsMemory(sizeof(int), _length);

    internal static async Task<BridgeUtf8Frame?> ReadAsync(Stream stream, CancellationToken ct)
    {
        byte[] header = new byte[sizeof(int)];
        int read = await stream.ReadAsync(header, ct).ConfigureAwait(false);
        if (read == 0) return null;
        try { await stream.ReadExactlyAsync(header.AsMemory(read), ct).ConfigureAwait(false); }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated message header.", ex); }
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > BridgeProtocol.MaxMessageBytes) throw new InvalidDataException("Message size is not allowed.");
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length + sizeof(int));
        bool transferred = false;
        try
        {
            header.CopyTo(buffer, 0);
            try { await stream.ReadExactlyAsync(buffer.AsMemory(sizeof(int), length), ct).ConfigureAwait(false); }
            catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated message body.", ex); }
            // Reject malformed wire UTF-8 rather than letting an invalid byte
            // become a replacement character in a filename or command.
            try { _ = StrictUtf8.GetCharCount(buffer, sizeof(int), length); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid UTF-8 message.", ex); }
            var frame = new BridgeUtf8Frame(buffer, length);
            transferred = true;
            return frame;
        }
        finally { if (!transferred) ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal async Task WriteAsync(Stream stream, CancellationToken ct)
    {
        var buffer = _buffer ?? throw new ObjectDisposedException(nameof(BridgeUtf8Frame));
        await stream.WriteAsync(buffer.AsMemory(0, _length + sizeof(int)), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        byte[]? buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is not null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
    }
}
