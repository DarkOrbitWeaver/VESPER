using System.Diagnostics;

namespace Vesper.Engine;

/// <summary>Estimates time remaining from recent unique byte progress.</summary>
internal sealed class TransferEstimate
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(3);
    private readonly Queue<(long Time, long Bytes)> _samples = new(17);
    private long? _dipStarted;
    private long? _lastRateUpdate;
    private long? _lastAdvance;
    private long _lastBytes;
    private double _rate;
    private double? _lastSeconds;
    private double? _tailReferenceSeconds;

    public double Rate => Volatile.Read(ref _rate);
    public TimeSpan? Remaining { get; private set; }
    public bool Estimating { get; private set; }
    public bool WaitingForData { get; private set; }

    public void Reset()
    {
        _samples.Clear();
        _lastRateUpdate = null;
        _lastAdvance = null;
        _lastBytes = 0;
        Volatile.Write(ref _rate, 0);
        _dipStarted = null;
        _lastSeconds = null;
        _tailReferenceSeconds = null;
        Remaining = null;
        Estimating = false;
        WaitingForData = false;
    }

    public void Sample(long now, long bytes, long? total)
    {
        // A restarted or invalidated partial must not inherit a rate from its old bytes.
        if (_samples.Count > 0 && bytes < _lastBytes) Reset();
        if (_lastAdvance is null || bytes > _lastBytes) _lastAdvance = now;
        _lastBytes = bytes;
        _samples.Enqueue((now, bytes));
        while (_samples.Count > 1 && Stopwatch.GetElapsedTime(_samples.Peek().Time, now) > Window)
            _samples.Dequeue();

        var first = _samples.Peek();
        double seconds = Stopwatch.GetElapsedTime(first.Time, now).TotalSeconds;
        long advanced = bytes - first.Bytes;
        WaitingForData = Stopwatch.GetElapsedTime(_lastAdvance!.Value, now) >= Window;
        if (WaitingForData)
        {
            Volatile.Write(ref _rate, 0);
            _lastRateUpdate = null;
        }
        else if (seconds >= 0.5 && advanced > 0
            && (_lastRateUpdate is null || Stopwatch.GetElapsedTime(_lastRateUpdate.Value, now) >= TimeSpan.FromSeconds(1)))
        {
            double measured = advanced / seconds;
            double rate = Rate;
            double elapsed = _lastRateUpdate is long last ? Stopwatch.GetElapsedTime(last, now).TotalSeconds : 0;
            // Time-based smoothing: timer jitter and bursty parallel reads do not change its response.
            double weight = 1 - Math.Exp(-elapsed / 2.5);
            Volatile.Write(ref _rate, rate <= 0 ? measured : rate + (measured - rate) * weight);
            _lastRateUpdate = now;
        }
        Remaining = null;
        Estimating = false;
        if (total is not > 0 || bytes >= total)
        {
            _dipStarted = null;
            _lastSeconds = null;
            _tailReferenceSeconds = null;
            return;
        }

        long remaining = total.Value - bytes;
        double? estimate = !WaitingForData && seconds >= 0.5 && advanced > 0 ? remaining * seconds / advanced : null;
        bool tail = bytes >= total.Value * 0.95;
        if (tail) _tailReferenceSeconds ??= _lastSeconds ?? estimate;
        else _tailReferenceSeconds = null;
        bool tailDip = _tailReferenceSeconds is double reference
            && (estimate is null || estimate.Value > reference * 2 && estimate.Value - reference >= 5);
        bool recovered = estimate is double current && _tailReferenceSeconds is double prior
            && current <= Math.Max(prior * 2, prior + 1);
        if (tail && (tailDip || _dipStarted.HasValue && !recovered))
        {
            _dipStarted ??= now;
            if (Stopwatch.GetElapsedTime(_dipStarted.Value, now) < Window)
            {
                Estimating = true;
                return;
            }
            _tailReferenceSeconds = estimate;
        }
        else if (tail && estimate < _tailReferenceSeconds) _tailReferenceSeconds = estimate;
        _dipStarted = null;
        // The short window detects tail stalls; the displayed rate and ETA share
        // the smoothed measurement. Once a tail slowdown persists, follow it.
        if (tail && tailDip && estimate is double slow && slow > 0)
            Volatile.Write(ref _rate, remaining / slow);
        double? displayed = !WaitingForData && Rate > 0 ? remaining / Rate : null;
        _lastSeconds = displayed;
        Remaining = displayed is double value && value < TimeSpan.MaxValue.TotalSeconds - 1
            ? TimeSpan.FromSeconds(value) : null;
        Estimating = !WaitingForData && Remaining is null;
    }
}
