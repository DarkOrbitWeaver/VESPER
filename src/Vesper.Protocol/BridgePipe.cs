using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Vesper.Shared;

namespace Vesper.Engine;

public static class BridgePipe
{
    /// <summary>Per-user pipe name, so another Windows account on the same PC can neither reach nor squat it.</summary>
    public static string NameForCurrentUser() => SetupExitProtocol.PipeNameForCurrentUser();

    public static string NameForCurrentUser(string purpose) => WindowsObjectNames.NameForCurrentUser(purpose);

    internal static string NameForIdentity(string purpose, string identity) => WindowsObjectNames.NameForIdentity(purpose, identity);

    /// <summary>One request, one response, then close. Used by the native-messaging host.</summary>
    public static async Task<string> RequestAsync(string pipeName, string json, TimeSpan connectTimeout, TimeSpan replyTimeout,
        CancellationToken ct, bool bringReviewForward = false)
    {
        await using var client = await ConnectAsync(pipeName, connectTimeout, ct).ConfigureAwait(false);
        if (bringReviewForward) AllowDesktopForeground(client);
        return await ExchangeAsync(client, json, replyTimeout, ct).ConfigureAwait(false);
    }

    // Transfer existing Windows foreground permission only; never bypass focus policy.
    public static void AllowDesktopForeground(NamedPipeClientStream client)
    {
        if (OperatingSystem.IsWindows() && GetNamedPipeServerProcessId(client.SafePipeHandle, out uint processId))
            _ = AllowSetForegroundWindow(processId);
    }

    public static async Task<NamedPipeClientStream> ConnectAsync(string pipeName, TimeSpan timeout, CancellationToken ct)
    {
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(timeout);
            try { await client.ConnectAsync(connect.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { throw new TimeoutException("VESPER is not accepting connections."); }
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    // The caller serializes exchanges; the body session never pipelines frames.
    public static async Task<string> ExchangeAsync(Stream client, string json, TimeSpan replyTimeout, CancellationToken ct)
    {
        using var reply = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reply.CancelAfter(replyTimeout);
        await BridgeProtocol.WriteFrameAsync(client, json, reply.Token).ConfigureAwait(false);
        return await BridgeProtocol.ReadFrameAsync(client, reply.Token).ConfigureAwait(false)
            ?? throw new InvalidDataException("VESPER closed the connection without answering.");
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
