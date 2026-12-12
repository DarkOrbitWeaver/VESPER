using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MonoTorrent;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.Messages.UdpTracker;
using MonoTorrent.Trackers;
using ReusableTasks;

namespace VESPER;

// MonoTorrent 3.0.2 ignores its caller's cancellation token during UDP exchanges.
// Keep its BEP 15 message codecs, but own the connected socket and cancellable
// send/receive lifetime. The caller serializes access and pins the resolved IP.
internal sealed class CancellableUdpTracker(IPEndPoint endpoint, Uri uri) : ITrackerConnection
{
    private long _connectionId;
    private long _connectedAt;
    public Uri Uri => uri;
    public bool CanScrape => true;

    private async Task<long> ConnectAsync(CancellationToken ct)
    {
        if (_connectedAt != 0 && Stopwatch.GetElapsedTime(_connectedAt) < TimeSpan.FromMinutes(1))
            return _connectionId;
        var reply = await ExchangeAsync<ConnectResponseMessage>(new ConnectMessage(), ct).ConfigureAwait(false);
        _connectionId = reply.ConnectionId;
        _connectedAt = Stopwatch.GetTimestamp();
        return _connectionId;
    }

    private async Task<T> ExchangeAsync<T>(UdpTrackerMessage message, CancellationToken ct) where T : UdpTrackerMessage
    {
        using var socket = new UdpClient(endpoint.AddressFamily);
        socket.Connect(endpoint);
        ReadOnlyMemory<byte> bytes = message.Encode();
        // Keep retry intervals bounded and preserve the original three attempts.
        foreach (int seconds in new[] { 5, 10, 20 })
        {
            ct.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                await socket.SendAsync(bytes, attempt.Token).ConfigureAwait(false);
                while (true)
                {
                    var packet = await socket.ReceiveAsync(attempt.Token).ConfigureAwait(false);
                    if (packet.Buffer.Length < 8) continue;
                    var reply = UdpTrackerMessage.DecodeMessage(packet.Buffer, MessageType.Response, endpoint.AddressFamily);
                    if (reply.TransactionId != message.TransactionId) continue;
                    if (reply is ErrorMessage error) throw new IOException(error.Error ?? "UDP tracker error.");
                    if (reply is T expected) return expected;
                    throw new InvalidDataException("Unexpected UDP tracker response.");
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        throw new TimeoutException("UDP tracker did not respond.");
    }

    private static InfoHash[] Hashes(InfoHashes hashes) =>
        new[] { hashes.V1, hashes.V2 }.OfType<InfoHash>().ToArray();

    public async ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest parameters, CancellationToken token)
    {
        try
        {
            long id = await ConnectAsync(token).ConfigureAwait(false);
            int port = parameters.GetReportedAddress(endpoint.AddressFamily == AddressFamily.InterNetwork ? "ipv4" : "ipv6").port;
            var peers = new Dictionary<InfoHash, IList<PeerInfo>>();
            TimeSpan interval = TimeSpan.FromMinutes(1);
            foreach (var hash in Hashes(parameters.InfoHashes))
            {
                var response = await ExchangeAsync<AnnounceResponseMessage>(
                    new AnnounceMessage(RandomNumberGenerator.GetInt32(int.MaxValue), id, parameters, hash, port), token).ConfigureAwait(false);
                peers[hash] = response.Peers;
                if (response.Interval > interval) interval = response.Interval;
            }
            return new AnnounceResponse(TrackerState.Ok, peers, minUpdateInterval: interval);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or SocketException)
        { _connectedAt = 0; return new AnnounceResponse(TrackerState.Offline, failureMessage: "Tracker did not respond."); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { _connectedAt = 0; return new AnnounceResponse(TrackerState.InvalidResponse, failureMessage: "Invalid tracker response."); }
    }

    public async ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest parameters, CancellationToken token)
    {
        try
        {
            long id = await ConnectAsync(token).ConfigureAwait(false);
            var hashes = Hashes(parameters.InfoHashes);
            var response = await ExchangeAsync<ScrapeResponseMessage>(
                new ScrapeMessage(RandomNumberGenerator.GetInt32(int.MaxValue), id, hashes.ToList()), token).ConfigureAwait(false);
            if (response.Scrapes.Count != hashes.Length) throw new InvalidDataException("Incomplete scrape response.");
            var info = new Dictionary<InfoHash, ScrapeInfo>();
            for (int i = 0; i < hashes.Length; i++)
            {
                var scrape = response.Scrapes[i];
                info.Add(hashes[i], new ScrapeInfo(complete: scrape.Seeds, downloaded: scrape.Complete, incomplete: scrape.Leeches));
            }
            return new ScrapeResponse(TrackerState.Ok, info);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or SocketException)
        { _connectedAt = 0; return new ScrapeResponse(TrackerState.Offline, failureMessage: "Tracker did not respond."); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { _connectedAt = 0; return new ScrapeResponse(TrackerState.InvalidResponse, failureMessage: "Invalid tracker response."); }
    }
}
