using System.Net;
using System.Text.Json;
using MonoTorrent;
using MonoTorrent.Client;
using Vesper.Engine;

namespace VESPER;

// Torrents are multi-file transfers, not HTTP jobs disguised as single files.
// State is independent of the HTTP database and the peer engine is created only
// when the user opens or restores a torrent.
internal sealed record TorrentRecord(Guid Id, string Name, string Destination, DateTime CreatedUtc,
    Dictionary<string, Priority> Selection, bool Wanted, bool Seed,
    double[]? LastProgress = null, bool LastHashChecked = false, string? LastMetadataIdentity = null);
internal sealed record TorrentFileView(string Path, long Length, Priority Priority, double Percent);
internal sealed record TorrentView(TorrentRecord Record, TorrentState State, long Length, double Percent,
    long Speed, int Peers, bool Complete, string Error, TorrentFileView[] Files);

internal sealed class TorrentTransfers : IAsyncDisposable
{
    internal const int MaxMetadataBytes = 8 * 1024 * 1024;
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1);
    // Never hold this synchronous view lock across an await. Async controls own _gate.
    private readonly object _viewGate = new();
    private readonly Dictionary<Guid, (TorrentRecord Record, TorrentManager Manager)> _entries = [];
    private sealed record DormantTorrent(TorrentView View, InfoHashes Hashes);
    private readonly Dictionary<Guid, DormantTorrent> _dormant = [];
    private ClientEngine? _client;
    internal bool HasLiveClient => Volatile.Read(ref _client) is not null;
    private TorrentNetworkPolicy? _networkPolicy;
    internal TorrentNetworkPolicy.DiscoveryProgress Discovery => _networkPolicy?.Discovery ?? default;
    private readonly bool _allowPrivateNetworks;
    private Task<byte[]>? _metadataLookup;
    private CancellationTokenSource? _metadataCancellation;
    private bool _loaded, _closing, _schedulePaused;
    private readonly HashSet<Guid> _scheduleHeld = [];
    private readonly bool _direct;
    private int _downloadLimit, _uploadLimit;
    private readonly Func<ClientEngine>? _createClient;
    internal TorrentTransfers(string dataDirectory, bool direct, int downloadLimit, int uploadLimit = 0, Func<ClientEngine>? createClient = null, bool allowPrivateNetworks = false)
    {
        _root = Path.Combine(dataDirectory, "torrents");
        _direct = direct;
        _downloadLimit = Math.Max(0, downloadLimit);
        _uploadLimit = Math.Max(0, uploadLimit);
        _createClient = createClient;
        _allowPrivateNetworks = allowPrivateNetworks;
    }

    internal int ActiveDownloadCount
    {
        get
        {
            lock (_viewGate)
            {
                int count = 0;
                foreach (var entry in _entries.Values)
                    if (entry.Manager.State is not (TorrentState.Stopped or TorrentState.Paused or TorrentState.Error or TorrentState.Seeding))
                        count++;
                return count;
            }
        }
    }

    internal bool HasScheduleHeld { get { lock (_viewGate) return _scheduleHeld.Count > 0; } }

    internal int CurrentDownloadLimit => Volatile.Read(ref _downloadLimit);
    internal int CurrentUploadLimit => Volatile.Read(ref _uploadLimit);

    internal async Task UpdateRateLimitsAsync(int downloadLimit, int uploadLimit = -1)
    {
        int nextDown = Math.Max(0, downloadLimit);
        int nextUp = uploadLimit < 0 ? Volatile.Read(ref _uploadLimit) : Math.Max(0, uploadLimit);
        await _gate.WaitAsync();
        try
        {
            if (_closing) return;
            if (_downloadLimit == nextDown && _uploadLimit == nextUp) return;
            _downloadLimit = nextDown;
            _uploadLimit = nextUp;
            if (_client is not null)
            {
                var updated = new EngineSettingsBuilder(_client.Settings)
                {
                    MaximumDownloadRate = _downloadLimit,
                    MaximumUploadRate = _uploadLimit
                }.ToSettings();
                await _client.UpdateSettingsAsync(updated);
            }
        }
        finally { _gate.Release(); }
    }

    internal async Task ApplyScheduleAsync(bool allowed)
    {
        await _gate.WaitAsync();
        try
        {
            if (_closing) return;
            _schedulePaused = !allowed;
            if (!allowed)
            {
                foreach (var (record, manager) in _entries.Values.ToArray())
                {
                    if (record.Wanted && manager.State is not (TorrentState.Stopped or TorrentState.Paused or TorrentState.Error))
                    {
                        lock (_viewGate) _scheduleHeld.Add(record.Id);
                        await manager.StopAsync();
                    }
                }
                await ReleaseUnusedClientLockedAsync();
                return;
            }
            if (_scheduleHeld.Count == 0) return;
            foreach (Guid id in _scheduleHeld.ToArray())
            {
                if (_dormant.TryGetValue(id, out var dormant) && dormant.View.Record.Wanted)
                    await WakeDormantAsync(id, dormant);
                else if (_entries.TryGetValue(id, out var entry) && entry.Record.Wanted
                    && entry.Manager.State is TorrentState.Stopped or TorrentState.Paused)
                {
                    CheckPaths(entry.Manager.Torrent!, entry.Record.Destination);
                    await entry.Manager.StartAsync();
                }
                lock (_viewGate) _scheduleHeld.Remove(id);
            }
        }
        finally { _gate.Release(); }
    }
    internal static bool HasSaved(string dataDirectory) => Directory.Exists(Path.Combine(dataDirectory, "torrents"))
        && Directory.EnumerateFiles(Path.Combine(dataDirectory, "torrents"), "*.json").Any();
    internal static bool IsMagnet(string? value) => value is { Length: > 0 and <= 16384 }
        && value.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase) && MagnetLink.TryParse(value, out _);
    internal static bool IsTorrentUrl(string? value) => UrlPolicy.TryParse(value, out Uri uri, out _)
        && uri.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase);
    private string Manifest(Guid id) => Path.Combine(_root, id.ToString("N") + ".json");
    private string Metadata(Guid id) => Path.Combine(_root, id.ToString("N") + ".torrent");

    private ClientEngine Client()
    {
        if (!_direct) throw new InvalidOperationException("Torrent transfers use direct peer connections. Switch VESPER to Direct network mode before starting a torrent.");
        ObjectDisposedException.ThrowIf(_closing, this);
        Directory.CreateDirectory(_root);
        EnsureUnlinked(_root);
        if (_client is not null) return _client;
        if (_createClient is not null) return _client = _createClient();
        var policy = new TorrentNetworkPolicy(_allowPrivateNetworks);
        try
        {
            _client = new ClientEngine(new EngineSettingsBuilder
            {
                CacheDirectory = Path.Combine(_root, "cache"),
                AutoSaveLoadFastResume = true,
                FastResumeMode = FastResumeMode.Accurate,
                AllowPortForwarding = false,
                AllowLocalPeerDiscovery = false,
                MaximumDownloadRate = _downloadLimit,
                MaximumUploadRate = _uploadLimit,
                MaximumConnections = 80,
                MaximumOpenFiles = 32,
                DiskCacheBytes = 4 * 1024 * 1024,
                UsePartialFiles = true
            }.ToSettings(), policy.Factories());
            _networkPolicy = policy;
            return _client;
        }
        catch { policy.Dispose(); throw; }
    }
    internal static void EnsureUnlinked(string path)
    {
        for (string? current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (!File.Exists(current) && !Directory.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Torrent destination contains a linked file or directory.");
        }
    }
    internal static void ValidateMetadata(Torrent torrent)
    {
        if (torrent.Files.Count is < 1 or > 10000 || torrent.Size < 0)
            throw new InvalidDataException("Invalid or excessive torrent file list.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in torrent.Files)
        {
            if (file.Length < 0 || string.IsNullOrWhiteSpace(file.Path) || Path.IsPathRooted(file.Path))
                throw new InvalidDataException("Unsafe torrent file path.");
            var parts = file.Path.Replace('\\', '/').Split('/');
            string prefix = "";
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0 || part is "." or ".." || FileNames.Sanitize(part) != part)
                    throw new InvalidDataException("Unsafe torrent file name.");
                prefix = prefix.Length == 0 ? part : prefix + "/" + part;
                if (i < parts.Length - 1)
                {
                    if (paths.Contains(prefix)) throw new InvalidDataException("Conflicting torrent file paths.");
                    directories.Add(prefix);
                }
            }
            if (directories.Contains(prefix) || !paths.Add(prefix))
                throw new InvalidDataException("Conflicting torrent file paths.");
        }
    }
    internal static async Task<byte[]> ReadMetadataAsync(Stream stream, CancellationToken ct)
    {
        using var output = new MemoryStream();
        byte[] buffer = new byte[65536];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > MaxMetadataBytes) throw new InvalidDataException("Torrent metadata exceeds 8 MiB.");
            output.Write(buffer, 0, read);
        }
        if (output.Length == 0) throw new InvalidDataException("Empty torrent metadata.");
        return output.ToArray();
    }
    internal async Task<byte[]> ResolveMagnetAsync(string magnet, CancellationToken ct)
    {
        if (!IsMagnet(magnet)) throw new InvalidDataException("Invalid magnet link.");
        Task<byte[]> lookup;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await _gate.WaitAsync(ct);
        try
        {
            var client = Client();
            var link = MagnetLink.Parse(magnet);
            if (client.Contains(link.InfoHashes)) throw new InvalidOperationException("This torrent is already in VESPER.");
            if (_metadataLookup is not null) throw new InvalidOperationException("Another magnet link is being resolved.");
            _metadataCancellation = cancellation;
            _networkPolicy?.BeginMetadata(link.InfoHashes, cancellation.Token);
            _metadataLookup = lookup = ReadMagnetAsync(client, link, cancellation.Token);
        }
        finally { _gate.Release(); }

        // Peer discovery may take minutes. It must not hold the control gate.
        try
        {
            byte[] result = await lookup.ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                _metadataLookup = null;
                _networkPolicy?.EndMetadata();
                _metadataCancellation = null;
            }
            finally { _gate.Release(); }
        }
    }

    // A canceled lookup or abandoned selection must not retain an otherwise
    // unused peer engine. Registered managers continue owning their client.
    internal async Task ReleaseUnusedClientAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await ReleaseUnusedClientLockedAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    // When no transfer needs the engine, retain only the last verified display
    // snapshot and the library's fast-resume cache. No listeners, disk manager
    // or peer managers remain resident. Never evict intentional seeding.
    private async Task ReleaseUnusedClientLockedAsync()
    {
        if (_closing || _metadataLookup is not null || _client is null
            || _entries.Values.Any(e => e.Manager.State != TorrentState.Stopped)) return;
        var client = _client;
        foreach (var (record, manager) in _entries.Values.ToArray())
        {
            TorrentView view = LiveView(record, manager);
            var saved = record with
            {
                LastProgress = view.Files.Select(f => f.Percent).ToArray(),
                LastHashChecked = manager.HashChecked,
                LastMetadataIdentity = MetadataIdentity(manager.InfoHashes)
            };
            Save(saved);
            var dormant = new DormantTorrent(view with { Record = saved, Speed = 0, Peers = 0 }, manager.InfoHashes);
            // Readers must stop using the manager before MonoTorrent disposes it.
            lock (_viewGate)
            {
                _dormant.Add(saved.Id, dormant);
                _entries.Remove(saved.Id);
            }
            try
            {
                if (!await client.RemoveAsync(manager, RemoveMode.KeepAllData).ConfigureAwait(false))
                    throw new InvalidOperationException("The stopped torrent could not be detached.");
            }
            catch
            {
                // All remaining managers are stopped. Keep durable history and
                // release the entire engine below, rather than revive a possibly
                // disposed manager.
                System.Diagnostics.Trace.TraceWarning("Stopped torrent detach failed; releasing idle client.");
            }
        }
        var policy = _networkPolicy;
        _client = null;
        _networkPolicy = null;
        try { await Task.Run(client.Dispose).ConfigureAwait(false); }
        finally { policy?.Dispose(); }
    }

    private static async Task<byte[]> ReadMagnetAsync(ClientEngine client, MagnetLink link, CancellationToken ct)
    {
        var metadata = await client.DownloadMetadataAsync(link, ct).ConfigureAwait(false);
        if (metadata.Length is < 1 or > MaxMetadataBytes) throw new InvalidDataException("Invalid torrent metadata size.");
        byte[] bytes = metadata.ToArray();
        ValidateMetadata(Torrent.Load(bytes));
        return bytes;
    }

    private static TorrentSettings Settings() => new TorrentSettingsBuilder { CreateContainingDirectory = false }.ToSettings();
    private static void WriteAtomic(string path, byte[] bytes)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(true); }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private void Save(TorrentRecord record) => WriteAtomic(Manifest(record.Id), JsonSerializer.SerializeToUtf8Bytes(record, TorrentJson.Default.TorrentRecord));
    private static bool ValidPriority(Priority value) => value is Priority.DoNotDownload or Priority.Low or Priority.Normal or Priority.High;
    private static void CheckPaths(Torrent torrent, string destination)
    {
        ValidateMetadata(torrent);
        EnsureUnlinked(destination);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)) + Path.DirectorySeparatorChar;
        foreach (var file in torrent.Files)
        {
            string full = Path.GetFullPath(Path.Combine(destination, file.Path));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new IOException("Torrent file escapes its folder.");
            EnsureUnlinked(full);
            EnsureUnlinked(full + ".part");
        }
    }
    private static bool SelectedComplete(TorrentManager manager) => manager.HashChecked
        && manager.Files.Any(file => file.Priority != Priority.DoNotDownload)
        && manager.Files.Where(file => file.Priority != Priority.DoNotDownload).All(file => file.Length == 0 || file.BitField.AllTrue);
    private static void ValidateRecord(TorrentRecord record, Torrent torrent)
    {
        if (!PathSafety.TryResolveFolder(record.Destination, false, out _, out string error)) throw new IOException(error);
        CheckPaths(torrent, record.Destination);
        if (record.Selection.Count != torrent.Files.Count || torrent.Files.Any(f => !record.Selection.TryGetValue(f.Path, out var p) || !ValidPriority(p))
            || record.Selection.Values.All(p => p == Priority.DoNotDownload))
            throw new InvalidDataException("Invalid saved torrent selection.");
    }

    private async Task<Torrent> ReadSavedTorrentAsync(TorrentRecord record)
    {
        await using var stream = File.OpenRead(Metadata(record.Id));
        return Torrent.Load(await ReadMetadataAsync(stream, CancellationToken.None));
    }

    private static string MetadataIdentity(InfoHashes hashes) => (hashes.V1?.ToHex() ?? "") + ":" + (hashes.V2?.ToHex() ?? "");

    private static TorrentView DormantView(TorrentRecord record, Torrent torrent)
    {
        ValidateRecord(record, torrent);
        var progress = record.LastProgress;
        bool valid = record.LastHashChecked && record.LastMetadataIdentity == MetadataIdentity(torrent.InfoHashes)
            && progress is not null && progress.Length == torrent.Files.Count
            && progress.All(p => double.IsFinite(p) && p is >= 0 and <= 100);
        var files = torrent.Files.Select((f, index) =>
        {
            double percent = valid ? progress![index] : 0;
            // Cached progress is history, not a new verification. Missing or
            // resized completed files must not be presented as complete.
            if (percent >= 100 && f.Length > 0)
            {
                var file = new FileInfo(Path.Combine(record.Destination, f.Path));
                if (!file.Exists || file.Length != f.Length) percent = 0;
            }
            return new TorrentFileView(f.Path, f.Length, record.Selection[f.Path], percent);
        }).ToArray();
        return BuildView(record, TorrentState.Stopped, files, 0, 0,
            valid && files.Where(f => f.Priority != Priority.DoNotDownload).All(f => f.Percent >= 100), "");
    }

    private async Task WakeDormantAsync(Guid id, DormantTorrent dormant)
    {
        TorrentRecord record = dormant.View.Record;
        var torrent = await ReadSavedTorrentAsync(record);
        if (torrent.InfoHashes != dormant.Hashes) throw new InvalidDataException("Saved torrent metadata changed.");
        var manager = await RegisterAsync(record, torrent);
        lock (_viewGate)
        {
            _dormant.Remove(id);
            _entries.Add(id, (record, manager));
        }
        await manager.StartAsync();
    }

    private async Task<TorrentManager> RegisterAsync(TorrentRecord record, Torrent torrent)
    {
        ValidateRecord(record, torrent);
        var manager = await Client().AddAsync(torrent, record.Destination, Settings());
        try
        {
            foreach (var file in manager.Files)
            {
                EnsureUnlinked(file.FullPath);
                EnsureUnlinked(file.DownloadIncompleteFullPath);
                EnsureUnlinked(file.DownloadCompleteFullPath);
                await manager.SetFilePriorityAsync(file, record.Selection[file.Path]);
            }
            return manager;
        }
        catch { await Client().RemoveAsync(manager); throw; }
    }
    internal async Task RestoreAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_loaded || _closing) return;
            if (!Directory.Exists(_root)) { _loaded = true; return; }
            EnsureUnlinked(_root);
            var errors = new List<string>();
            foreach (string path in Directory.EnumerateFiles(_root, "*.json"))
            {
                try
                {
                    if (new FileInfo(path).Length > MaxMetadataBytes) throw new InvalidDataException("Oversized torrent state.");
                    var record = JsonSerializer.Deserialize(await File.ReadAllBytesAsync(path), TorrentJson.Default.TorrentRecord)
                        ?? throw new InvalidDataException("Invalid torrent state.");
                    if (!string.Equals(path, Manifest(record.Id), StringComparison.OrdinalIgnoreCase)
                        || _entries.ContainsKey(record.Id) || _dormant.ContainsKey(record.Id)) continue;
                    var torrent = await ReadSavedTorrentAsync(record);
                    if (_dormant.Values.Any(e => e.Hashes == torrent.InfoHashes)
                        || _client?.Contains(torrent.InfoHashes) == true)
                        throw new InvalidDataException("Duplicate saved torrent.");
                    if ((!record.Wanted || _schedulePaused) && record.LastProgress is not null)
                    {
                        var dormant = new DormantTorrent(DormantView(record, torrent), torrent.InfoHashes);
                        lock (_viewGate) _dormant.Add(record.Id, dormant);
                    }
                    else
                    {
                        // Legacy inactive manifests get one ordinary framework
                        // restore to preserve existing fast-resume history.
                        var manager = await RegisterAsync(record, torrent);
                        lock (_viewGate) _entries.Add(record.Id, (record, manager));
                        if (record.Wanted && !_schedulePaused) await manager.StartAsync();
                    }
                    if (record.Wanted && _schedulePaused) lock (_viewGate) _scheduleHeld.Add(record.Id);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { errors.Add(Path.GetFileName(path) + ": " + ex.Message); }
            }
            _loaded = true;
            await ReleaseUnusedClientLockedAsync();
            if (errors.Count > 0) throw new IOException("Some torrents could not be restored; their data was kept.\n" + string.Join("\n", errors));
        }
        finally { _gate.Release(); }
    }
    internal async Task<Guid> AddAsync(byte[] bytes, string folder, IReadOnlyDictionary<string, Priority> selection, bool start, bool seed = false)
    {
        if (bytes.Length is < 1 or > MaxMetadataBytes) throw new InvalidDataException("Invalid torrent metadata size.");
        var torrent = Torrent.Load(bytes);
        ValidateMetadata(torrent);
        await _gate.WaitAsync();
        try
        {
            if (!PathSafety.TryResolveFolder(folder, true, out string destination, out string error)) throw new IOException(error);
            EnsureUnlinked(destination);
            if (_dormant.Values.Any(e => e.Hashes == torrent.InfoHashes)
                || _client?.Contains(torrent.InfoHashes) == true)
                throw new InvalidOperationException("This torrent is already in VESPER.");
            var client = Client();
            Guid id = Guid.NewGuid();
            string name = FileNames.Sanitize(torrent.Name);
            string target = Path.Combine(destination, name);
            if (File.Exists(target) || Directory.Exists(target)) target += "-" + id.ToString("N")[..8];
            if (File.Exists(target) || Directory.Exists(target)) throw new IOException("Torrent destination already exists.");
            Directory.CreateDirectory(target);
            var record = new TorrentRecord(id, name, target, DateTime.UtcNow, new(selection), start, seed);
            var manager = await RegisterAsync(record, torrent);
            try
            {
                WriteAtomic(Metadata(id), bytes);
                Save(record);
                lock (_viewGate) _entries.Add(id, (record, manager));
            }
            catch { await client.RemoveAsync(manager); throw; }
            if (start)
            {
                if (_schedulePaused) lock (_viewGate) _scheduleHeld.Add(id);
                else await manager.StartAsync();
            }
            await ReleaseUnusedClientLockedAsync();
            return id;
        }
        finally { _gate.Release(); }
    }
    internal TorrentView[] Views()
    {
        // Async controls may resume on a different thread; protect collection ownership.
        // MonoTorrent continues to own and synchronize its live manager state/bitfields.
        lock (_viewGate) return _entries.Values.Select(entry => LiveView(entry.Record, entry.Manager))
            .Concat(_dormant.Values.Select(entry => entry.View)).ToArray();
    }

    private static TorrentView LiveView(TorrentRecord record, TorrentManager manager)
    {
        var files = manager.Files.Select(f => new TorrentFileView(f.Path, f.Length, f.Priority,
            manager.HashChecked ? f.Length == 0 ? 100 : f.BitField.PercentComplete : 0)).ToArray();
        return BuildView(record, manager.State, files, manager.Monitor.DownloadRate,
            manager.OpenConnections, SelectedComplete(manager),
            manager.State == TorrentState.Error ? manager.Error?.ToString() ?? "Torrent error" : "");
    }

    private static TorrentView BuildView(TorrentRecord record, TorrentState state, TorrentFileView[] files,
        long speed, int peers, bool complete, string error)
    {
        var selected = files.Where(f => f.Priority != Priority.DoNotDownload).ToArray();
        long length = selected.Sum(f => f.Length);
        double percent = length == 0 ? (complete ? 100 : 0) : selected.Sum(f => f.Length * f.Percent) / length;
        return new TorrentView(record, state, length, Math.Clamp(percent, 0, 100), speed, peers, complete, error, files);
    }
    internal async Task SetSelectionAsync(Guid id, IReadOnlyDictionary<string, Priority> selection, bool seed)
    {
        await _gate.WaitAsync();
        try
        {
            if (_closing) return;
            if (_dormant.TryGetValue(id, out var dormant))
            {
                var files = dormant.View.Files;
                if (selection.Count != files.Length || selection.Values.All(p => p == Priority.DoNotDownload)
                    || files.Any(f => !selection.TryGetValue(f.Path, out var p) || !ValidPriority(p)))
                    throw new InvalidDataException("Choose at least one file and valid priorities.");
                var updatedRecord = dormant.View.Record with { Selection = new(selection), Seed = seed };
                var updated = files.Select(f => f with { Priority = selection[f.Path] }).ToArray();
                var view = BuildView(updatedRecord, TorrentState.Stopped, updated, 0, 0,
                    updatedRecord.LastHashChecked && updated.Where(f => f.Priority != Priority.DoNotDownload).All(f => f.Percent >= 100), "");
                Save(updatedRecord);
                lock (_viewGate) _dormant[id] = dormant with { View = view };
                return;
            }
            if (!_entries.TryGetValue(id, out var entry)) return;
            var (record, manager) = entry;
            if (selection.Count != manager.Files.Count || selection.Values.All(p => p == Priority.DoNotDownload)
                || manager.Files.Any(f => !selection.TryGetValue(f.Path, out var p) || !ValidPriority(p)))
                throw new InvalidDataException("Choose at least one file and valid priorities.");
            var next = record with { Selection = new(selection), Seed = seed };
            Save(next);
            lock (_viewGate) _entries[id] = (next, manager);
            foreach (var file in manager.Files) await manager.SetFilePriorityAsync(file, selection[file.Path]);
        }
        finally { _gate.Release(); }
    }
    internal async Task ControlAsync(Guid id, bool start)
    {
        await _gate.WaitAsync();
        try
        {
            if (_closing) return;
            if (_dormant.TryGetValue(id, out var dormant))
            {
                var updatedRecord = dormant.View.Record with { Wanted = start };
                if (start)
                {
                    var torrent = await ReadSavedTorrentAsync(updatedRecord);
                    if (torrent.InfoHashes != dormant.Hashes) throw new InvalidDataException("Saved torrent metadata changed.");
                    ValidateRecord(updatedRecord, torrent);
                }
                Save(updatedRecord);
                dormant = dormant with { View = dormant.View with { Record = updatedRecord } };
                lock (_viewGate)
                {
                    _dormant[id] = dormant;
                    if (start && _schedulePaused) _scheduleHeld.Add(id);
                    else _scheduleHeld.Remove(id);
                }
                if (start && !_schedulePaused) await WakeDormantAsync(id, dormant);
                return;
            }
            if (!_entries.TryGetValue(id, out var entry)) return;
            var (record, manager) = entry;
            if (start) CheckPaths(manager.Torrent!, record.Destination);
            var next = record with { Wanted = start };
            Save(next);
            lock (_viewGate) _entries[id] = (next, manager);
            if (start)
            {
                if (_schedulePaused) lock (_viewGate) _scheduleHeld.Add(id);
                else
                {
                    lock (_viewGate) _scheduleHeld.Remove(id);
                    await manager.StartAsync();
                }
            }
            else
            {
                lock (_viewGate) _scheduleHeld.Remove(id);
                if (manager.State != TorrentState.Stopped) await manager.StopAsync();
            }
            await ReleaseUnusedClientLockedAsync();
        }
        finally { _gate.Release(); }
    }
    internal async Task StopCompletedAsync()
    {
        if (!_gate.Wait(0)) return;
        try
        {
            if (_closing) return;
            foreach (var (record, manager) in _entries.Values.ToArray())
            {
                if (!record.Seed && manager.State is TorrentState.Seeding or TorrentState.Downloading && SelectedComplete(manager))
                {
                    var next = record with { Wanted = false };
                    Save(next);
                    lock (_viewGate) _entries[record.Id] = (next, manager);
                    await manager.StopAsync();
                }
            }
            await ReleaseUnusedClientLockedAsync();
        }
        finally { _gate.Release(); }
    }
    internal async Task RemoveAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            if (_closing) return;
            if (_dormant.TryGetValue(id, out var dormant))
            {
                // Only delete the app-owned resume cache, never payload files.
                string cache = new EngineSettingsBuilder { CacheDirectory = Path.Combine(_root, "cache") }
                    .ToSettings().GetFastResumePath(dormant.Hashes);
                EnsureUnlinked(cache);
                if (File.Exists(cache)) File.Delete(cache);
                File.Delete(Manifest(id));
                lock (_viewGate) { _scheduleHeld.Remove(id); _dormant.Remove(id); }
                File.Delete(Metadata(id));
                return;
            }
            if (!_entries.TryGetValue(id, out var entry)) return;
            if (entry.Manager.State != TorrentState.Stopped) await entry.Manager.StopAsync();
            await Client().RemoveAsync(entry.Manager);
            // Removing a row never deletes payload files. The user can delete them in Explorer.
            File.Delete(Manifest(id));
            lock (_viewGate) _scheduleHeld.Remove(id);
            lock (_viewGate) _entries.Remove(id);
            File.Delete(Metadata(id));
            await ReleaseUnusedClientLockedAsync();
        }
        finally { _gate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _closing = true;
            if (_metadataLookup is { } lookup)
            {
                _metadataCancellation?.Cancel();
                try { await lookup.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning("Torrent metadata lookup ended: {0}", ex.GetType().Name);
                }
            }
            if (_client is not null)
            {
                try
                {
                    var stopping = _entries.Values.Where(entry => entry.Manager.State != TorrentState.Stopped)
                        .Select(entry => entry.Manager.StopAsync(TimeSpan.FromSeconds(2))).ToArray();
                    await Task.WhenAll(stopping).ConfigureAwait(false);
                }
                finally
                {
                    // Finish any view reader before invalidating managers, but never
                    // call the library's disposal code while holding the view lock.
                    lock (_viewGate)
                    {
                        _entries.Clear();
                        _dormant.Clear();
                        _scheduleHeld.Clear();
                    }
                    try { _client.Dispose(); }
                    finally
                    {
                        _client = null;
                        _networkPolicy?.Dispose();
                        _networkPolicy = null;
                    }
                }
            }
            else lock (_viewGate) { _entries.Clear(); _dormant.Clear(); _scheduleHeld.Clear(); }
        }
        finally { _gate.Release(); }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(TorrentRecord))] internal partial class TorrentJson : System.Text.Json.Serialization.JsonSerializerContext { }
