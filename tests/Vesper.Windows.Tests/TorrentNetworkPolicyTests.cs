using System.Net;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Dht;
using MonoTorrent.Connections.TrackerServer;
using MonoTorrent.Trackers;
using VESPER;

namespace Vesper.Windows.Tests;

public sealed class TorrentNetworkPolicyTests
{
    private static readonly InfoHashes Hash = MagnetLink.Parse(
        "magnet:?xt=urn:btih:0123456789012345678901234567890123456789").InfoHashes;

    [Theory]
    [InlineData("ipv4://127.0.0.1:6881")]
    [InlineData("ipv4://192.168.1.1:6881")]
    [InlineData("ipv4://169.254.169.254:80")]
    [InlineData("ipv6://[::1]:6881")]
    [InlineData("ipv6://[::ffff:127.0.0.1]:6881")]
    [InlineData("ipv6://[fc00::1]:6881")]
    public void Private_peer_candidates_are_refused_before_socket_creation(string address)
    {
        using var policy = new TorrentNetworkPolicy(false);
        Assert.Null(policy.Factories().CreatePeerConnection(new Uri(address)));
        using var permitted = new TorrentNetworkPolicy(true);
        using var peer = permitted.Factories().CreatePeerConnection(new Uri(address));
        Assert.NotNull(peer);
    }

    [Theory]
    [InlineData("http://127.0.0.1:80/announce")]
    [InlineData("https://[::1]/announce")]
    [InlineData("udp://127.0.0.1:6969/announce")]
    [InlineData("udp://[::ffff:127.0.0.1]:6969/announce")]
    [InlineData("http://localhost./announce")]
    public void Private_tracker_literals_are_refused(string address)
    {
        using var policy = new TorrentNetworkPolicy(false);
        Assert.Null(policy.Factories().CreateTracker(new Uri(address)));
        using var permitted = new TorrentNetworkPolicy(true);
        Assert.NotNull(permitted.Factories().CreateTracker(new Uri(address)));
    }

    [Fact]
    public void Public_peer_and_tracker_schemes_remain_available_without_connecting()
    {
        using var policy = new TorrentNetworkPolicy(false);
        var factories = policy.Factories();
        using var v4 = factories.CreatePeerConnection(new Uri("ipv4://8.8.8.8:6881"));
        using var v6 = factories.CreatePeerConnection(new Uri("ipv6://[2606:4700:4700::1111]:6881"));
        Assert.NotNull(v4);
        Assert.NotNull(v6);
        Assert.NotNull(factories.CreateTracker(new Uri("http://tracker.example.test/announce")));
        Assert.NotNull(factories.CreateTracker(new Uri("https://tracker.example.test/announce")));
        Assert.NotNull(factories.CreateTracker(new Uri("udp://tracker.example.test:6969/announce")));
    }

    [Fact]
    public async Task Resolved_private_HTTP_tracker_and_webseed_never_open_a_socket()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        int dns = 0;
        using var policy = new TorrentNetworkPolicy(false, (host, ct) =>
        {
            Assert.Equal("tracker.example.test", host);
            Interlocked.Increment(ref dns);
            return Task.FromResult(new[] { IPAddress.Loopback, IPAddress.IPv6Loopback });
        });
        var factories = policy.Factories();
        using var webseed = factories.CreateHttpClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            webseed.GetAsync($"http://tracker.example.test:{port}/payload", deadline.Token));
        var tracker = factories.CreateTracker(new Uri($"http://tracker.example.test:{port}/announce"))!;
        await tracker.AnnounceAsync(Request(), deadline.Token);
        Assert.NotEqual(TrackerState.Ok, tracker.Status);
        Assert.True(dns >= 2); // The tracker uses the guarded factory too.
        Assert.False(server.Pending());
    }

    [Fact]
    public async Task Explicit_LAN_HTTP_tracker_keeps_hostname_and_connects_to_pinned_IP()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var policy = new TorrentNetworkPolicy(true, (host, ct) =>
        {
            Assert.Equal("tracker.example.test", host);
            return Task.FromResult(new[] { IPAddress.Loopback });
        });
        var tracker = policy.Factories().CreateTracker(new Uri($"http://tracker.example.test:{port}/announce"))!;
        Task serve = Task.Run(async () =>
        {
            using var client = await server.AcceptTcpClientAsync(deadline.Token);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, false, 1024, true);
            string? request = await reader.ReadLineAsync(deadline.Token);
            Assert.StartsWith("GET /announce?", request);
            bool originalHost = false;
            while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 } line)
                originalHost |= line.Equals($"Host: tracker.example.test:{port}", StringComparison.OrdinalIgnoreCase);
            Assert.True(originalHost);
            byte[] body = "d8:intervali60e5:peers0:e"u8.ToArray();
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), deadline.Token);
            await stream.WriteAsync(body, deadline.Token);
        });
        await tracker.AnnounceAsync(Request(), deadline.Token);
        await serve;
        Assert.Equal(TrackerState.Ok, tracker.Status);
    }

    [Fact]
    public async Task UDP_tracker_resolves_before_sending_and_permitted_LAN_announce_works()
    {
        using var listener = new UdpTrackerListener(new IPEndPoint(IPAddress.Loopback, 0));
        using var server = new MonoTorrent.TrackerServer.TrackerServer { AllowUnregisteredTorrents = true };
        server.RegisterListener(listener);
        int announced = 0;
        server.PeerAnnounced += (_, _) => Interlocked.Increment(ref announced);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (listener.LocalEndPoint is not { Port: > 0 }) await Task.Delay(20, deadline.Token);
        string url = $"udp://tracker.example.test:{listener.LocalEndPoint.Port}/announce";
        Task<IPAddress[]> Resolve(string host, CancellationToken ct)
        {
            Assert.Equal("tracker.example.test", host);
            return Task.FromResult(new[] { IPAddress.Loopback });
        }
        using var blocked = new TorrentNetworkPolicy(false, Resolve);
        var denied = blocked.Factories().CreateTracker(new Uri(url))!;
        await denied.AnnounceAsync(Request(), deadline.Token);
        Assert.NotEqual(TrackerState.Ok, denied.Status);
        Assert.Equal(0, Volatile.Read(ref announced));

        using var allowed = new TorrentNetworkPolicy(true, Resolve);
        var permitted = allowed.Factories().CreateTracker(new Uri(url))!;
        await permitted.AnnounceAsync(Request(), deadline.Token);
        Assert.Equal(TrackerState.Ok, permitted.Status);
        Assert.Equal(1, Volatile.Read(ref announced));
        Assert.Equal(new Uri(url), permitted.Uri);
    }
    [Fact]
    public async Task Silent_udp_tracker_cancels_the_metadata_scope_without_waiting_for_retries()
    {
        using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var cancellation = new CancellationTokenSource();
        using var policy = new TorrentNetworkPolicy(true);
        var tracker = policy.Factories().CreateTracker(new Uri($"udp://127.0.0.1:{((IPEndPoint)listener.Client.LocalEndPoint!).Port}/announce"))!;
        policy.BeginMetadata(Hash, cancellation.Token);
        var pending = tracker.AnnounceAsync(Request(), CancellationToken.None).AsTask();
        await listener.ReceiveAsync(deadline.Token);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        cancellation.Cancel();
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
        Assert.NotEqual(TrackerState.Ok, tracker.Status);
        await tracker.AnnounceAsync(Request().WithClientEvent(TorrentEvent.Stopped), CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, listener.Available);
        policy.EndMetadata();
    }


    [Fact]
    public async Task DHT_guard_filters_both_incoming_and_outgoing_datagrams()
    {
        var inner = new DhtFixture();
        using var policy = new TorrentNetworkPolicy(false);
        var listener = new TorrentNetworkPolicy.GuardedDhtListener(inner, policy);
        int received = 0;
        listener.MessageReceived += (_, _) => received++;
        var local = new IPEndPoint(IPAddress.Loopback, 6881);
        var publicPeer = new IPEndPoint(IPAddress.Parse("8.8.8.8"), 6881);
        await listener.SendAsync(new byte[] { 1 }, local);
        await listener.SendAsync(new byte[] { 1 }, publicPeer);
        inner.Receive(local);
        inner.Receive(publicPeer);
        Assert.Equal(1, inner.Sent);
        Assert.Equal(1, received);
        using var allow = new TorrentNetworkPolicy(true);
        var allowed = new TorrentNetworkPolicy.GuardedDhtListener(inner, allow);
        await allowed.SendAsync(new byte[] { 1 }, local);
        Assert.Equal(2, inner.Sent);
    }

    private static AnnounceRequest Request() => new(0, 0, 1024, TorrentEvent.Started, Hash,
        false, new byte[20], _ => ("127.0.0.1", 6881), true);

    private sealed class DhtFixture : IDhtListener
    {
        public int Sent;
        public IPEndPoint? LocalEndPoint => null;
        public ListenerStatus Status => default;
        public event EventHandler<EventArgs>? StatusChanged;
        public event Action<ReadOnlyMemory<byte>, IPEndPoint>? MessageReceived;
        public Task SendAsync(ReadOnlyMemory<byte> data, IPEndPoint endpoint) { Sent++; return Task.CompletedTask; }
        public void Receive(IPEndPoint endpoint) => MessageReceived?.Invoke(new byte[] { 1 }, endpoint);
        public void Start() => StatusChanged?.Invoke(this, EventArgs.Empty);
        public void Stop() => StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}
