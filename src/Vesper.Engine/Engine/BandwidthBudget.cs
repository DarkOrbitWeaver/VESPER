namespace Vesper.Engine;

/// <summary>
/// Allocates one global download bandwidth ceiling across HTTP/media transfers and BitTorrent transfers
/// so the combined throughput stays within the user's configured limit rather than letting each subsystem
/// independently consume 100% of the cap.
/// </summary>
public static class BandwidthBudget
{
    private const long MinimumSubsystemFloorBytes = 16 * 1024;

    public readonly record struct Allocation(long HttpBytesPerSecond, int TorrentDownloadBytesPerSecond);

    public static Allocation Allocate(long globalBytesPerSecond, int activeHttpTransfers, int activeTorrentTransfers)
    {
        if (globalBytesPerSecond <= 0) return new Allocation(0, 0);

        int httpCount = Math.Max(0, activeHttpTransfers);
        int torrentCount = Math.Max(0, activeTorrentTransfers);
        int cappedGlobal = (int)Math.Min(globalBytesPerSecond, int.MaxValue);

        if (httpCount == 0 || torrentCount == 0)
            return new Allocation(globalBytesPerSecond, cappedGlobal);

        if (globalBytesPerSecond == 1)
            return new Allocation(1, 1);

        long floor = Math.Min(MinimumSubsystemFloorBytes, globalBytesPerSecond / 4);
        long proportionalHttp = (long)Math.Round(
            (double)globalBytesPerSecond * httpCount / (httpCount + torrentCount),
            MidpointRounding.AwayFromZero);

        long minHttp = Math.Max(1, floor);
        long maxHttp = Math.Max(minHttp, globalBytesPerSecond - Math.Max(1, floor));
        long httpShare = Math.Clamp(proportionalHttp, minHttp, maxHttp);
        long torrentShare = Math.Max(1, globalBytesPerSecond - httpShare);

        if (torrentShare > int.MaxValue)
        {
            long overflow = torrentShare - int.MaxValue;
            torrentShare = int.MaxValue;
            httpShare = Math.Min(globalBytesPerSecond - torrentShare, httpShare + overflow);
        }

        return new Allocation(httpShare, (int)torrentShare);
    }
}
