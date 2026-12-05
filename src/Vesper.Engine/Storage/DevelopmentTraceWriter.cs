using System.Text.Json;
using System.Threading.Channels;

namespace Vesper.Engine;

// Created only in development builds. No file I/O or serialization on transfer threads.
internal sealed class DevelopmentTraceWriter : IDisposable
{
    private readonly record struct Pending(AcquisitionTimelineEvent Observation, DateTime ReceivedUtc, long? Dropped = null);
    private readonly Channel<Pending> _queue = Channel.CreateBounded<Pending>(new BoundedChannelOptions(4096)
    { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });
    private const long DefaultRotationBytes = 8 * 1024 * 1024;
    private readonly long _rotationBytes;
    private readonly Task _worker;
    private readonly string? _build;
    private readonly Guid _session = Guid.NewGuid();
    private readonly DateTime _started = DateTime.UtcNow;
    private long _dropped, _sequence, _written;
    public string Path { get; }

    public DevelopmentTraceWriter(string path, string? build, long rotationBytes = DefaultRotationBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rotationBytes);
        Path = path;
        _build = build;
        _rotationBytes = rotationBytes;
        _worker = Task.Run(DrainAsync);
    }

    public void Enqueue(AcquisitionTimelineEvent observation)
    {
        if (!_queue.Writer.TryWrite(new(observation, DateTime.UtcNow))) Interlocked.Increment(ref _dropped);
    }

    private string Line(Pending pending)
    {
        var row = pending.Observation;
        row = row with { Detail = Diagnostics.Scrub(row.Detail) };
        return JsonSerializer.Serialize(new { schemaVersion = 2, build = _build, sessionId = _session,
            sequence = ++_sequence, receivedUtc = pending.ReceivedUtc,
            observationsWrittenBeforeBatch = _written, droppedObservations = pending.Dropped,
            observedBeforeSession = DateTime.TryParse(row.Utc, out DateTime utc) && utc.ToUniversalTime() < _started.AddSeconds(-2),
            observation = row, trainingEligible = false }, BridgeProtocol.Json);
    }

    private async Task DrainAsync()
    {
        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            var batch = new List<Pending>(128);
            while (batch.Count < 128 && _queue.Reader.TryRead(out Pending item)) batch.Add(item);
            long lost = Interlocked.Exchange(ref _dropped, 0);
            int observations = batch.Count;
            if (lost > 0) batch.Insert(0, new(new(null, null, null, null, DateTime.UtcNow.ToString("O"),
                "trace-loss", $"Dropped {lost} diagnostic observations", "trace-overflow", "diagnostics", "failure"), DateTime.UtcNow, lost));
            try
            {
                if (File.Exists(Path) && new FileInfo(Path).Length >= _rotationBytes)
                    File.Move(Path, Path + ".previous", overwrite: true);
                await File.AppendAllLinesAsync(Path, batch.Select(Line)).ConfigureAwait(false);
                _written += observations;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Interlocked.Add(ref _dropped, observations + lost);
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
