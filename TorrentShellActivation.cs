using System.IO.Pipes;
using Vesper.Engine;

namespace VESPER;

// Separate, current-user-only shell activation. The browser protocol never
// accepts local file paths. Each request is bounded and requires one exact
// torrent operand, not an arbitrary command line.
internal static class TorrentShellActivation
{
    internal static string PipeName => BridgePipe.NameForCurrentUser("VESPER.TorrentActivation");

    internal static bool Valid(string? operand)
    {
        if (TorrentTransfers.IsMagnet(operand)) return true;
        if (string.IsNullOrWhiteSpace(operand) || operand.Length > 32767 || operand.Contains('\0')) return false;
        try
        {
            return Path.IsPathFullyQualified(operand)
                && !operand.StartsWith(@"\\", StringComparison.Ordinal)
                && Path.GetExtension(operand).Equals(".torrent", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
    }

    internal static async Task<bool> ForwardAsync(string pipe, string operand, CancellationToken ct = default)
    {
        if (!Valid(operand)) return false;
        try
        {
            return await BridgePipe.RequestAsync(pipe, operand, TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(3), ct, bringReviewForward: true).ConfigureAwait(false) == "accepted";
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        { return false; }
    }

    internal static async Task ServeAsync(string pipe, Func<string, bool> accept, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
                request.CancelAfter(TimeSpan.FromSeconds(3));
                string? operand = await BridgeProtocol.ReadFrameAsync(server, request.Token).ConfigureAwait(false);
                bool accepted = Valid(operand) && accept(operand!);
                await BridgeProtocol.WriteFrameAsync(server, accepted ? "accepted" : "rejected", request.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                // A disconnected client cannot disable subsequent activations.
                if (!ct.IsCancellationRequested) await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }
}
