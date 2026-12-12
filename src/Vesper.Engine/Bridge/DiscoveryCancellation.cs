using System.Diagnostics;

namespace Vesper.Engine;

/// <summary>Short-lived cancellation of read-only discovery, never of accepted transfer requests.</summary>
internal sealed class DiscoveryCancellation
{
    private sealed class Entry(CancellationTokenSource source)
    {
        internal readonly CancellationTokenSource Source = source;
        internal readonly TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Cancelling;
        internal bool Completing;
    }

    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _active = [];
    // A control frame may overtake a queued lookup. Keep only bounded, short-lived IDs.
    private readonly Dictionary<Guid, long> _early = [];
    private const int EarlyLimit = 64;
    private static readonly TimeSpan EarlyLifetime = TimeSpan.FromMinutes(1);

    internal static bool IsDiscovery(string type) =>
        type is "media-options" or "media-source-options" or "media-range-options" or "media-group-options";

    internal async Task<BridgeResponse> RunAsync(BridgeRequest request,
        Func<BridgeRequest, CancellationToken, Task<BridgeResponse>> handler, CancellationToken ct)
    {
        if (!IsDiscovery(request.Type) || !Guid.TryParseExact(request.Id, "D", out Guid id) || id == Guid.Empty)
            return await handler(request, ct).ConfigureAwait(false);

        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var entry = new Entry(source);
        lock (_gate)
        {
            PruneEarly();
            if (_early.Remove(id))
            {
                source.Dispose();
                return BridgeResponse.Fail(request.Id, "cancelled", "Media discovery was cancelled.");
            }
            if (!_active.TryAdd(id, entry))
            {
                source.Dispose();
                return BridgeResponse.Fail(request.Id, "busy", "This discovery request is already active.");
            }
        }

        try
        {
            source.Token.ThrowIfCancellationRequested();
            var response = await handler(request, source.Token).ConfigureAwait(false);
            return source.IsCancellationRequested
                ? BridgeResponse.Fail(request.Id, "cancelled", "Media discovery was cancelled.")
                : response;
        }
        finally
        {
            Task? cancelling;
            lock (_gate)
            {
                entry.Completing = true;
                cancelling = entry.Cancelling;
            }
            try
            {
                if (cancelling is not null) await cancelling.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Media discovery cancellation callback failed: {0}", ex.GetType().Name);
            }
            finally
            {
                source.Dispose();
                lock (_gate)
                {
                    _active.Remove(id);
                    entry.Completed.TrySetResult();
                }
            }
        }
    }

    internal async Task<BridgeResponse> CancelAsync(BridgeRequest request, CancellationToken ct)
    {
        if (request.DiscoveryOperation is not Guid id || id == Guid.Empty)
            return BridgeResponse.Fail(request.Id, "invalid", "Invalid discovery operation.");
        Entry? entry;
        lock (_gate)
        {
            PruneEarly();
            if (!_active.TryGetValue(id, out entry))
            {
                if (!_early.ContainsKey(id) && _early.Count >= EarlyLimit)
                    _early.Remove(_early.MinBy(pair => pair.Value).Key);
                _early[id] = Stopwatch.GetTimestamp();
                return BridgeResponse.Success(request.Id, "No active discovery operation.");
            }
            if (!entry.Completing) entry.Cancelling ??= entry.Source.CancelAsync();
        }

        // Do not acknowledge active cancellation until resolver cleanup has joined.
        await entry.Completed.Task.WaitAsync(ct).ConfigureAwait(false);
        return BridgeResponse.Success(request.Id, "Media discovery ended.");
    }

    private void PruneEarly()
    {
        long now = Stopwatch.GetTimestamp();
        foreach (Guid id in _early.Where(pair => Stopwatch.GetElapsedTime(pair.Value, now) >= EarlyLifetime)
                     .Select(pair => pair.Key).ToArray())
            _early.Remove(id);
    }
}
