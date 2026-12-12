using System.Net;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Dht;
using MonoTorrent.Connections.Peer;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.Trackers;
using ReusableTasks;
using Vesper.Engine;

namespace VESPER;

// MonoTorrent 3.0.2 has independent HTTP, UDP tracker, DHT and peer paths.
// Install guards at the actual transport boundaries, not only on magnet input.
internal sealed class TorrentNetworkPolicy(bool allowPrivate,
    Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null) : IDisposable
{
    private readonly Dictionary<AddressFamily, SocketsHttpHandler> _handlers = [];
    private bool _disposed;
    internal readonly record struct DiscoveryProgress(int Started, int Replies, int Failed, int AdvertisedPeers,
        int PeerAttempts, int DhtSent, int DhtReceived, int Blocked);
    private sealed record MetadataLookup(InfoHashes Hashes, CancellationToken Token)
    {
        internal int Started, Replies, Failed, AdvertisedPeers, PeerAttempts, DhtSent, DhtReceived, Blocked;
        internal DiscoveryProgress Snapshot() => new(Volatile.Read(ref Started), Volatile.Read(ref Replies),
            Volatile.Read(ref Failed), Volatile.Read(ref AdvertisedPeers), Volatile.Read(ref PeerAttempts),
            Volatile.Read(ref DhtSent), Volatile.Read(ref DhtReceived), Volatile.Read(ref Blocked));
    }
    private DiscoveryProgress _lastDiscovery;
    internal DiscoveryProgress Discovery => Volatile.Read(ref _metadata)?.Snapshot() ?? _lastDiscovery;
    private MetadataLookup? _metadata;
    internal void BeginMetadata(InfoHashes hashes, CancellationToken token) => Volatile.Write(ref _metadata, new MetadataLookup(hashes, token));
    internal void EndMetadata()
    {
        if (Interlocked.Exchange(ref _metadata, null) is { } previous) _lastDiscovery = previous.Snapshot();
    }

    private CancellationTokenSource? MetadataDeadline(InfoHashes hashes, CancellationToken token, bool stopping)
    {
        var lookup = Volatile.Read(ref _metadata);
        if (lookup is null || lookup.Hashes != hashes) return null;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lookup.Token);
        // A metadata lookup is not a long-lived payload transfer. Slow
        // announces must not monopolize discovery or final tracker shutdown.
        linked.CancelAfter(TimeSpan.FromSeconds(stopping ? 2 : 12));
        return linked;
    }

    internal bool Allows(IPAddress address) => allowPrivate || UrlPolicy.IsPublicAddress(address);

    internal Factories Factories()
    {
        var defaults = MonoTorrent.Factories.Default;
        return defaults
            .WithHttpClientCreator(CreateHttpClient)
            // Default tracker delegates capture the original HTTP factory in 3.0.2.
            .WithTrackerCreator("http", CreateHttpTracker)
            .WithTrackerCreator("https", CreateHttpTracker)
            .WithTrackerCreator("udp", CreateUdpTracker)
            .WithPeerConnectionCreator("ipv4", uri => CreatePeer(uri, AddressFamily.InterNetwork))
            .WithPeerConnectionCreator("ipv6", uri => CreatePeer(uri, AddressFamily.InterNetworkV6))
            .WithPeerConnectionListenerCreator(endpoint => new GuardedPeerListener(defaults.CreatePeerConnectionListener(endpoint), this))
            .WithDhtListenerCreator(endpoint => new GuardedDhtListener(defaults.CreateDhtListener(endpoint), this));
    }

    // In 3.0.2 the non-null delegate is called inside a catch-all factory;
    // rejection is converted to a null result before any socket is created.
    private IPeerConnection CreatePeer(Uri uri, AddressFamily family)
    {
        var lookup = Volatile.Read(ref _metadata);
        if (!AllowedPeer(uri, family))
        {
            if (lookup is not null) Interlocked.Increment(ref lookup.Blocked);
            throw new BlockedAddressException(uri.IdnHost);
        }
        if (lookup is not null) Interlocked.Increment(ref lookup.PeerAttempts);
        return MonoTorrent.Factories.Default.CreatePeerConnection(uri)
            ?? throw new InvalidOperationException("Unsupported peer endpoint.");
    }

    private bool AllowedPeer(Uri uri, AddressFamily family) =>
        uri.Port is > 0 and <= 65535 && string.IsNullOrEmpty(uri.UserInfo)
        && IPAddress.TryParse(uri.IdnHost, out var address)
        && address.AddressFamily == family && Allows(address);

    private bool AllowedTracker(Uri uri)
    {
        if (uri.Port is < 1 or > 65535 || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        try { UrlPolicy.EnsureAllowed(uri, allowPrivate); return true; }
        catch (BlockedAddressException) { return false; }
    }

    private ITracker CreateHttpTracker(Uri uri)
    {
        if (!AllowedTracker(uri)) throw new BlockedAddressException(uri.IdnHost);
        return new Tracker(new MetadataTracker(new HttpTrackerConnection(uri, CreateHttpClient, AddressFamily.InterNetwork), this),
            new MetadataTracker(new HttpTrackerConnection(uri, CreateHttpClient, AddressFamily.InterNetworkV6), this));
    }

    private ITracker CreateUdpTracker(Uri uri)
    {
        if (!AllowedTracker(uri)) throw new BlockedAddressException(uri.IdnHost);
        return new Tracker(new MetadataTracker(new PinnedUdpTracker(uri, AddressFamily.InterNetwork, this), this),
            new MetadataTracker(new PinnedUdpTracker(uri, AddressFamily.InterNetworkV6, this), this));
    }

    private async Task<IPAddress[]> ResolveAsync(string host, AddressFamily family, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Literal hosts never go through a second DNS lookup.
        IPAddress[] candidates = IPAddress.TryParse(host, out var literal)
            ? [literal] : await (resolve?.Invoke(host, ct) ?? Dns.GetHostAddressesAsync(host, ct)).ConfigureAwait(false);
        var allowed = candidates.Where(a => (family == AddressFamily.Unspecified || a.AddressFamily == family)
            && Allows(a)).Distinct().ToArray();
        if (allowed.Length == 0) throw new BlockedAddressException(host);
        return allowed;
    }

    internal HttpClient CreateHttpClient(AddressFamily family)
    {
        if (family is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            family = AddressFamily.Unspecified;
        lock (_handlers)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_handlers.TryGetValue(family, out var handler))
            {
                var socketFamily = family;
                handler = new SocketsHttpHandler
                {
                    UseProxy = false, // The torrent engine is explicitly Direct-only.
                    UseCookies = false,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
                    ConnectCallback = (context, ct) => ConnectHttpAsync(context, socketFamily, ct)
                };
                _handlers.Add(family, handler);
            }
            // MonoTorrent disposes its request-scoped clients. Retain only the
            // policy-scoped connection pools until the owning peer engine is released.
            var client = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(30),
                DefaultRequestVersion = HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("VESPER");
            return client;
        }
    }

    private async ValueTask<Stream> ConnectHttpAsync(SocketsHttpConnectionContext context, AddressFamily family, CancellationToken ct)
    {
        if (context.InitialRequestMessage.RequestUri is not { } uri
            || uri.Scheme is not ("http" or "https") || !AllowedTracker(uri))
            throw new BlockedAddressException(context.DnsEndPoint.Host);
        // Includes redirects and every new physical connection. Connect to the
        // approved IP, not the hostname which could resolve differently.
        var addresses = await ResolveAsync(context.DnsEndPoint.Host, family, ct).ConfigureAwait(false);
        SocketException? last = null;
        foreach (var address in addresses)
        {
            ct.ThrowIfCancellationRequested();
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex) { last = ex; socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw last ?? new SocketException((int)SocketError.HostUnreachable);
    }

    public void Dispose()
    {
        lock (_handlers)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var handler in _handlers.Values) handler.Dispose();
            _handlers.Clear();
        }
    }

    // Propagate the metadata lifetime even when MonoTorrent uses CancellationToken.None.
    private sealed class MetadataTracker(ITrackerConnection inner, TorrentNetworkPolicy policy) : ITrackerConnection
    {
        public Uri Uri => inner.Uri;
        public bool CanScrape => inner.CanScrape;
        public async ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest parameters, CancellationToken token)
        {
            using var scope = policy.MetadataDeadline(parameters.InfoHashes, token, parameters.ClientEvent == TorrentEvent.Stopped);
            var lookup = Volatile.Read(ref policy._metadata);
            if (scope is null || parameters.ClientEvent == TorrentEvent.Stopped) lookup = null;
            if (lookup is not null) Interlocked.Increment(ref lookup.Started);
            AnnounceResponse response;
            try { response = await inner.AnnounceAsync(parameters, scope?.Token ?? token); }
            catch (OperationCanceledException) { response = new AnnounceResponse(TrackerState.Offline, failureMessage: "Tracker request cancelled."); }
            if (lookup is not null)
            {
                if (response.State == TrackerState.Ok)
                {
                    Interlocked.Increment(ref lookup.Replies);
                    Interlocked.Add(ref lookup.AdvertisedPeers, response.Peers.Values.Sum(peers => peers.Count));
                }
                else Interlocked.Increment(ref lookup.Failed);
            }
            return response;
        }
        public async ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest parameters, CancellationToken token)
        {
            using var scope = policy.MetadataDeadline(parameters.InfoHashes, token, false);
            try { return await inner.ScrapeAsync(parameters, scope?.Token ?? token); }
            catch (OperationCanceledException) { return new ScrapeResponse(TrackerState.Offline, failureMessage: "Tracker request cancelled."); }
        }
    }

    // Refresh DNS and pin every UDP tracker request to an approved endpoint.
    private sealed class PinnedUdpTracker(Uri uri, AddressFamily family, TorrentNetworkPolicy policy) : ITrackerConnection
    {
        private readonly SemaphoreSlim _gate = new(1);
        private IPAddress? _address;
        private CancellableUdpTracker? _connection;
        public bool CanScrape => true;
        public Uri Uri => uri;

        private async Task<CancellableUdpTracker> Resolve(CancellationToken ct)
        {
            var addresses = await policy.ResolveAsync(uri.IdnHost, family, ct).ConfigureAwait(false);
            if (_address is null || !addresses.Contains(_address))
            {
                var address = addresses[0];
                _connection = new CancellableUdpTracker(new IPEndPoint(address, uri.Port), uri);
                _address = address;
            }
            return _connection!;
        }

        public async ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest parameters, CancellationToken token)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var connection = await Resolve(token).ConfigureAwait(false);
                return await connection.AnnounceAsync(parameters, token);
            }
            catch (Exception ex) when (ex is SocketException or BlockedAddressException)
            { return new AnnounceResponse(TrackerState.Offline, failureMessage: "No permitted tracker endpoint is available."); }
            finally { _gate.Release(); }
        }

        public async ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest parameters, CancellationToken token)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var connection = await Resolve(token).ConfigureAwait(false);
                return await connection.ScrapeAsync(parameters, token);
            }
            catch (Exception ex) when (ex is SocketException or BlockedAddressException)
            { return new ScrapeResponse(TrackerState.Offline, failureMessage: "No permitted tracker endpoint is available."); }
            finally { _gate.Release(); }
        }
    }

    internal sealed class GuardedDhtListener : IDhtListener
    {
        private readonly IDhtListener _inner;
        private readonly TorrentNetworkPolicy _policy;
        internal GuardedDhtListener(IDhtListener inner, TorrentNetworkPolicy policy)
        {
            _inner = inner; _policy = policy;
            _inner.MessageReceived += Receive;
        }
        public IPEndPoint? LocalEndPoint => _inner.LocalEndPoint;
        public ListenerStatus Status => _inner.Status;
        public event EventHandler<EventArgs>? StatusChanged
        { add => _inner.StatusChanged += value; remove => _inner.StatusChanged -= value; }
        public event Action<ReadOnlyMemory<byte>, IPEndPoint>? MessageReceived;
        private void Receive(ReadOnlyMemory<byte> data, IPEndPoint endpoint)
        {
            var lookup = Volatile.Read(ref _policy._metadata);
            if (_policy.Allows(endpoint.Address))
            {
                if (lookup is not null) Interlocked.Increment(ref lookup.DhtReceived);
                MessageReceived?.Invoke(data, endpoint);
            }
            else if (lookup is not null) Interlocked.Increment(ref lookup.Blocked);
        }
        public Task SendAsync(ReadOnlyMemory<byte> data, IPEndPoint endpoint)
        {
            var lookup = Volatile.Read(ref _policy._metadata);
            if (!_policy.Allows(endpoint.Address))
            {
                if (lookup is not null) Interlocked.Increment(ref lookup.Blocked);
                return Task.CompletedTask;
            }
            if (lookup is not null) Interlocked.Increment(ref lookup.DhtSent);
            return _inner.SendAsync(data, endpoint);
        }
        public void Start() => _inner.Start();
        public void Stop() => _inner.Stop();
    }

    internal sealed class GuardedPeerListener : IPeerConnectionListener
    {
        private readonly IPeerConnectionListener _inner;
        private readonly TorrentNetworkPolicy _policy;
        internal GuardedPeerListener(IPeerConnectionListener inner, TorrentNetworkPolicy policy)
        {
            _inner = inner; _policy = policy;
            _inner.ConnectionReceived += Receive;
        }
        public IPEndPoint? LocalEndPoint => _inner.LocalEndPoint;
        public IPEndPoint PreferredLocalEndPoint => _inner.PreferredLocalEndPoint;
        public ListenerStatus Status => _inner.Status;
        public event EventHandler<EventArgs>? StatusChanged
        { add => _inner.StatusChanged += value; remove => _inner.StatusChanged -= value; }
        public event EventHandler<PeerConnectionEventArgs>? ConnectionReceived;
        private void Receive(object? sender, PeerConnectionEventArgs args)
        {
            if (args.Connection.EndPoint is { } endpoint && _policy.Allows(endpoint.Address) && ConnectionReceived is { } receive)
                receive(this, args);
            else args.Connection.Dispose();
        }
        public void Start() => _inner.Start();
        public void Stop() => _inner.Stop();
    }
}
