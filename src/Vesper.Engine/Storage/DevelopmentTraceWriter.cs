using System.Threading.Channels;

namespace Vesper.Engine;

// Created only in development builds. No file I/O or serialization on transfer threads.
internal sealed class DevelopmentTraceWriter : IDisposable
{
    private readonly record struct Pending(AcquisitionTimelineEvent Observation, DateTime ReceivedUtc);
    private readonly Channel<Pending> _queue = Channel.CreateBounded<Pending>(new BoundedChannelOptions(4096)
    { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly Task _worker;
    private readonly string? _build;
    private readonly Guid _session = Guid.NewGuid();
    private readonly DateTime _started = DateTime.UtcNow;
    private long _dropped, _sequence;
    public string Path { get; }

    public DevelopmentTraceWriter(string path, string? build)
    {
        Path = path;
        _build = build;
        _worker = Task.Run(DrainAsync);
    }

    public void Enqueue(AcquisitionTimelineEvent observation)
    {
        if (!_queue.Writer.TryWrite(new(observation, DateTime.UtcNow))) Interlocked.Increment(ref _dropped);
    }

    internal sealed record TraceRow(int SchemaVersion, string? Build, Guid SessionId, long Sequence,
        DateTime ReceivedUtc, bool ObservedBeforeSession, AcquisitionTimelineEvent Observation, bool TrainingEligible);

    private string Line(Pending pending)
    {
        var row = pending.Observation;
        row = row with { Detail = Diagnostics.Scrub(row.Detail) };
        bool observedBeforeSession = DateTime.TryParse(row.Utc, out DateTime utc) && utc.ToUniversalTime() < _started.AddSeconds(-2);
        return BridgeJson.Encode(new TraceRow(2, _build, _session, ++_sequence, pending.ReceivedUtc,
            observedBeforeSession, row, false));
    }

    private async Task DrainAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            var batch = new List<Pending>(128);
            while (batch.Count < 128 && _queue.Reader.TryRead(out Pending item)) batch.Add(item);
            long lost = Interlocked.Exchange(ref _dropped, 0);
            if (lost > 0) batch.Insert(0, new(new(null, null, null, null, DateTime.UtcNow.ToString("O"),
                "trace-loss", $"Dropped {lost} diagnostic observations", "trace-overflow", "diagnostics", "failure"), DateTime.UtcNow));
            try
            {
                await File.AppendAllLinesAsync(Path, batch.Select(Line)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Interlocked.Add(ref _dropped, batch.Count + lost);
                System.Diagnostics.Trace.WriteLine("VESPER development trace write failed: " + ex.GetType().Name);
            }
        }
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        try { _worker.Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { /* diagnostic failure must not prevent shutdown */ }
    }
}
