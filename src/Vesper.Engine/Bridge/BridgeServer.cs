using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Vesper.Shared;

namespace Vesper.Engine;

/// <summary>
/// Listens on the per-user pipe and hands validated requests to a handler. Connections are short-lived;
/// discovery cancellation is scoped to an opaque short-lived request ID; there is no polling.
/// </summary>
public sealed class BridgeServer : IDisposable
{
    private readonly string _pipeName;
    private readonly Func<BridgeRequest, CancellationToken, Task<BridgeResponse>> _handler;
    private readonly Func<string, CancellationToken, Task<string?>>? _setupExitHandler;
    private readonly Action? _setupExitResponseWritten;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly DiscoveryCancellation _discoveryCancellation = new();
    private readonly HashSet<Task> _connections = [];
    internal const int MaxConnections = 32;
    private readonly SemaphoreSlim _slots = new(MaxConnections);
    private Task? _loop;
    private Task? _stopping;
    public BridgeServer(string pipeName, Func<BridgeRequest, CancellationToken, Task<BridgeResponse>> handler,
        Func<string, CancellationToken, Task<string?>>? setupExitHandler = null,
        Action? setupExitResponseWritten = null)
    {
        _pipeName = pipeName;
        _handler = handler;
        _setupExitHandler = setupExitHandler;
        _setupExitResponseWritten = setupExitResponseWritten;
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopping is not null, this);
            _loop ??= Task.Run(AcceptLoopAsync);
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await _slots.WaitAsync(_stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            NamedPipeServerStream pipe;
            try
            {
                pipe = new(_pipeName, PipeDirection.InOut, MaxConnections, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);   // only the same Windows user may connect
            }
            catch (IOException)
            {
                _slots.Release();
                try { await Task.Delay(100, _stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            catch { _slots.Release(); throw; }
            try
            {
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { await pipe.DisposeAsync().ConfigureAwait(false); }
                finally { _slots.Release(); }
                return;
            }
            catch (IOException)
            {
                try { await pipe.DisposeAsync().ConfigureAwait(false); }
                finally { _slots.Release(); }
                continue;
            }
            lock (_gate)
            {
                Task connection = Task.Run(async () =>
                {
                    try { await ServeAsync(pipe).ConfigureAwait(false); }
                    finally { _slots.Release(); }
                });
                _connections.Add(connection);
                _ = connection.ContinueWith(task =>
                {
                    if (task.Exception is { } error)
                        System.Diagnostics.Trace.TraceError("Browser bridge connection failed: {0}", error.GetBaseException().GetType().Name);
                    lock (_gate) _connections.Remove(task);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
        {
            string id = "unknown000";
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));      // bound idle/untrusted initial frames

                string? json = await BridgeProtocol.ReadFrameAsync(pipe, timeout.Token).ConfigureAwait(false);
                if (json is null) return;
                timeout.CancelAfter(TimeSpan.FromMinutes(5));       // valid requests may wait for the user

                if (SetupExitProtocol.TryReadRequest(json, out string setupRequestId))
                {
                    id = setupRequestId;
                    using var setupRequest = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                    Task<bool> clientClosed = WaitForSetupClientCloseAsync(pipe, setupRequest.Token);
                    Task<string?> setupResponse = _setupExitHandler is null
                        ? Task.FromResult<string?>(SetupExitProtocol.CreateResponse(id, accepted: false))
                        : _setupExitHandler(json, setupRequest.Token);
                    Task finished = await Task.WhenAny(setupResponse, clientClosed).ConfigureAwait(false);
                    if (finished == clientClosed && await clientClosed.ConfigureAwait(false))
                    {
                        setupRequest.Cancel();
                        try { _ = await setupResponse.ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                        return;
                    }

                    string responseJson = await setupResponse.ConfigureAwait(false)
                        ?? SetupExitProtocol.CreateResponse(id, accepted: false);
                    setupRequest.Cancel();
                    try { await clientClosed.ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    bool accepted = SetupExitProtocol.TryReadResponse(responseJson, id, out bool decision) && decision;
                    await SetupExitProtocol.WriteFrameAsync(pipe, responseJson, timeout.Token).ConfigureAwait(false);
                    if (accepted) _setupExitResponseWritten?.Invoke();
                    return;
                }

                BridgeResponse response;
                if (!BridgeProtocol.TryParse(json, out BridgeRequest request, out string error))
                {
                    response = BridgeResponse.Fail(id, "invalid", error);
                }
                else
                {
                    id = request.Id;
                    if (request.BrowserBody is { Session: true } body)
                    {
                        if (body.Operation != "begin")
                        {
                            await BridgeProtocol.WriteFrameAsync(pipe,
                                BridgeProtocol.SerializeResponse(BridgeResponse.Fail(id, "invalid", "Start a browser body session first.")),
                                timeout.Token).ConfigureAwait(false);
                            return;
                        }
                        await ServeBodySessionAsync(pipe, request, timeout.Token).ConfigureAwait(false);
                        return;
                    }
                    try
                    {
                        response = request.Type == "media-discovery-cancel"
                            ? await _discoveryCancellation.CancelAsync(request, timeout.Token).ConfigureAwait(false)
                            : await _discoveryCancellation.RunAsync(request, _handler, timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { response = BridgeResponse.Fail(id, "cancelled", "The request timed out."); }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Trace.TraceError("Browser bridge request failed: {0} ({1})", request.Type, ex.GetType().Name);
                        response = BridgeResponse.Fail(id, "internal-error", "VESPER could not process this request.");
                    }
                }
                await BridgeProtocol.WriteFrameAsync(pipe, BridgeProtocol.SerializeResponse(response), timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
            {
                // The peer went away or sent garbage. Nothing to recover; the connection is simply dropped.
            }
        }
    }
    // A session holds one transfer ID and accepts only sequential body commands.
    // Disconnect cancels unpublished bytes immediately; an accepted job is immutable.
    private async Task ServeBodySessionAsync(Stream pipe, BridgeRequest begin, CancellationToken firstToken)
    {
        string transferId = begin.BrowserBody!.TransferId;
        bool opened = false, ended = false;
        try
        {
            BridgeResponse initial = await _handler(begin, firstToken).ConfigureAwait(false);
            opened = initial.Ok;
            await BridgeProtocol.WriteFrameAsync(pipe, BridgeProtocol.SerializeResponse(initial), firstToken).ConfigureAwait(false);
            if (!opened) return;
            while (true)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                using var frame = await BridgeUtf8Frame.ReadAsync(pipe, timeout.Token).ConfigureAwait(false);
                if (frame is null) return;
                if (!BridgeProtocol.TryParse(frame.Json, out BridgeRequest request, out _)
                    || request.BrowserBody is not { Session: true } body
                    || body.TransferId != transferId || body.Operation is not ("append" or "finish" or "abort"))
                {
                    await BridgeProtocol.WriteFrameAsync(pipe,
                        BridgeProtocol.SerializeResponse(BridgeResponse.Fail("invalid000", "invalid", "Browser body session changed.")),
                        timeout.Token).ConfigureAwait(false);
                    return;
                }
                // Parsed body bytes and cloned metadata own their storage now.
                frame.Dispose();
                if (body.Operation == "finish") timeout.CancelAfter(TimeSpan.FromMinutes(10));
                BridgeResponse response = await _handler(request, timeout.Token).ConfigureAwait(false);
                ended = response.Ok && body.Operation is "finish" or "abort";
                await BridgeProtocol.WriteFrameAsync(pipe, BridgeProtocol.SerializeResponse(response), timeout.Token).ConfigureAwait(false);
                if (ended || !response.Ok) return;
            }
        }
        finally
        {
            if (opened && !ended)
            {
                // This may race a successful finish whose reply was lost. The engine
                // treats abort of an already accepted ID as a read-only receipt.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await _handler(begin with { BrowserBody = new BrowserBodyRequest("abort", transferId) }, cleanup.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
    }

    private static async Task<bool> WaitForSetupClientCloseAsync(Stream pipe, CancellationToken ct)
    {
        byte[] buffer = new byte[256];
        try
        {
            while (await pipe.ReadAsync(buffer, ct).ConfigureAwait(false) != 0) { }
            return true;
        }
        catch (IOException)
        {
            return true;
        }
    }

    public Task StopAsync()
    {
        lock (_gate) return _stopping ??= Task.Run(DrainAsync);
    }

    private async Task DrainAsync()
    {
        _stop.Cancel();
        try
        {
            if (_loop is not null) await _loop.ConfigureAwait(false);
        }
        finally
        {
            Task[] connections;
            lock (_gate) connections = [.. _connections];
            try { await Task.WhenAll(connections).ConfigureAwait(false); }
            finally { _slots.Dispose(); _stop.Dispose(); }
        }
    }

    public void Dispose()
    {
        try { StopAsync().Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException ex) { System.Diagnostics.Trace.WriteLine(ex.Message, "Browser bridge shutdown"); }
    }
}