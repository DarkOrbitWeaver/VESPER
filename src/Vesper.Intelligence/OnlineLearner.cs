using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vesper.Security;

namespace Vesper.Intelligence;

/// <summary>
/// Bounded local route-health estimates with a decaying Beta-Bernoulli UCB posterior.
/// </summary>
public sealed class OnlineLearner
{
    private const int MaxArms = 512;
    private const string SaltPrefix = "vesper-route-dpapi:1:";
    private const string SaltPurpose = "VESPER/route-history-salt/v1";
    private const int MaxWrappedSaltBytes = 8192;
    private const double HalfLifeHours = 168.0; // 7-day exponential half-life so site changes heal automatically
    private const double MaxEffectiveObservations = 32.0;

    public sealed record ArmPosterior(double Alpha, double Beta, double AvgThroughputBps, long UpdatedUnixMs,
        double ThroughputWeight = 0, double ChangeEvidence = 0)
    {
        public double Mean => Alpha / (Alpha + Beta);
        public double Variance => (Alpha * Beta) / (Math.Pow(Alpha + Beta, 2) * (Alpha + Beta + 1));
        public double UcbScore(double exploration = 1.25) => Mean + exploration * Math.Sqrt(Variance);
    }

    internal sealed class PersistedState
    {
        public string Salt { get; set; } = "";
        public Dictionary<string, ArmPosterior> Arms { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> Receipts { get; set; } = new(StringComparer.Ordinal);
    }

    private readonly object _gate = new();
    private readonly string? _persistencePath;
    private PersistedState _state = new() { Salt = Guid.NewGuid().ToString("N") };
    private string? _protectedSalt;
    private bool _persistenceBlocked;

    public OnlineLearner(string? persistencePath = null)
    {
        _persistencePath = persistencePath;
        LoadFromDisk();
    }

    public void RecordRouteOutcome(string domainOrProvider, string route, bool succeeded, double bytesPerSecond = 0, DateTimeOffset? now = null, string? receiptKey = null)
    {
        long ts = (now ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        lock (_gate)
        {
            string key = HashKey(domainOrProvider, route);
            if (receiptKey is { Length: > 0 and <= 8192 })
            {
                string receipt = HashKey(key, "receipt:" + (succeeded ? "positive:" : "negative:") + receiptKey);
                const long day = 24 * 60 * 60 * 1000;
                if (_state.Receipts.TryGetValue(receipt, out long previous) && previous >= ts - day) return;
                _state.Receipts[receipt] = ts;
                foreach (string stale in _state.Receipts.Where(pair => pair.Value < ts - day).Select(pair => pair.Key).ToArray()) _state.Receipts.Remove(stale);
                if (_state.Receipts.Count > 1024)
                    foreach (string oldest in _state.Receipts.OrderBy(pair => pair.Value).Take(_state.Receipts.Count - 1024).Select(pair => pair.Key).ToArray())
                        _state.Receipts.Remove(oldest);
            }
            ArmPosterior decayed = GetDecayedLocked(key, ts);
            // Only independently established discovery outcomes reach this learner.
            // Forget stale success evidence faster after a sustained adverse change.
            // A single structural miss does not reset an established route.
            double change = decayed.Alpha >= 5 && decayed.Mean >= 0.65
                ? Math.Max(0, decayed.ChangeEvidence + decayed.Mean - (succeeded ? 1.0 : 0.0) - 0.15)
                : 0;
            double alpha = decayed.Alpha, beta = decayed.Beta;
            if (change >= 1.6)
            {
                alpha = 1 + (alpha - 1) * 0.1;
                beta = 1 + (beta - 1) * 0.1;
                change = 0;
            }
            alpha += succeeded ? 1.0 : 0.0;
            beta += succeeded ? 0.0 : 1.0;
            double total = alpha + beta;
            if (total > MaxEffectiveObservations)
            {
                // Compress observations, not the Beta(1,1) prior. The
                // posterior remains bounded even when every outcome agrees.
                double scale = (MaxEffectiveObservations - 2) / (total - 2);
                alpha = 1.0 + (alpha - 1.0) * scale;
                beta = 1.0 + (beta - 1.0) * scale;
            }
            double speed = decayed.AvgThroughputBps, weight = decayed.ThroughputWeight;
            if (succeeded && double.IsFinite(bytesPerSecond) && bytesPerSecond > 0)
            {
                // Decay confidence in a measurement, not the physical rate.
                double fraction = 1 / (weight + 1);
                speed = speed * (1 - fraction) + bytesPerSecond * fraction;
                weight = Math.Min(30, weight + 1);
            }

            _state.Arms[key] = new ArmPosterior(alpha, beta, speed, ts, weight, change);
            TrimArmsLocked();
            SaveToDiskLocked();
        }
    }

    public string? SelectBestRoute(string domainOrProvider, IReadOnlyList<string> candidateRoutes, DateTimeOffset? now = null)
    {
        if (candidateRoutes.Count == 0) return null;
        if (candidateRoutes.Count == 1) return candidateRoutes[0];
        long ts = (now ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        lock (_gate)
        {
            string? bestRoute = null;
            double bestScore = double.NegativeInfinity;
            foreach (string route in candidateRoutes)
            {
                string key = HashKey(domainOrProvider, route);
                ArmPosterior arm = GetDecayedLocked(key, ts);
                double throughputBonus = arm.AvgThroughputBps > 0 ? Math.Min(0.12, Math.Log10(1 + arm.AvgThroughputBps / 1_000_000.0) * 0.06) * arm.ThroughputWeight / (arm.ThroughputWeight + 1) : 0;
                double score = arm.UcbScore() + throughputBonus;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestRoute = route;
                }
            }
            return bestRoute;
        }
    }

    private ArmPosterior GetDecayedLocked(string key, long nowMs)
    {
        if (!_state.Arms.TryGetValue(key, out ArmPosterior? prior))
            return new ArmPosterior(1.0, 1.0, 0, nowMs); // Uniform Beta(1,1) prior
        double elapsedHours = Math.Max(0, (nowMs - prior.UpdatedUnixMs) / 3_600_000.0);
        double decay = Math.Pow(0.5, elapsedHours / HalfLifeHours);
        double alpha = 1.0 + (prior.Alpha - 1.0) * decay;
        double beta = 1.0 + (prior.Beta - 1.0) * decay;
        return new ArmPosterior(alpha, beta, prior.AvgThroughputBps, nowMs,
            prior.ThroughputWeight * decay, prior.ChangeEvidence * decay);
    }

    private string HashKey(string scope, string arm)
    {
        byte[] bytes = Encoding.UTF8.GetBytes($"{_state.Salt}\n{scope.ToLowerInvariant().Trim()}\n{arm}");
        return Convert.ToHexString(SHA256.HashData(bytes).AsSpan(0, 12)).ToLowerInvariant();
    }

    private void TrimArmsLocked()
    {
        if (_state.Arms.Count <= MaxArms) return;
        foreach (string oldest in _state.Arms.OrderBy(kv => kv.Value.UpdatedUnixMs).Take(_state.Arms.Count - MaxArms).Select(kv => kv.Key).ToArray())
            _state.Arms.Remove(oldest);
    }

    private void LoadFromDisk()
    {
        if (string.IsNullOrWhiteSpace(_persistencePath) || !File.Exists(_persistencePath)) return;
        // Existing unreadable state is not disposable. Only a successful load
        // permits us to replace it with a new snapshot.
        _persistenceBlocked = true;
        try
        {
            FileInfo info = new(_persistencePath);
            if (info.Length is <= 0 or > 1024 * 1024) return;
            var loaded = JsonSerializer.Deserialize(File.ReadAllText(_persistencePath, Encoding.UTF8), LearnerJson.Default.PersistedState);
            if (loaded?.Salt is not { } salt || loaded.Arms is null) return;
            if (salt.StartsWith(SaltPrefix, StringComparison.Ordinal))
            {
                // A failed decrypt is not a request to discard learned history.
                // Keep the file untouched and learn in memory for this session.
                if (!OperatingSystem.IsWindows() || salt.Length > SaltPrefix.Length + ((MaxWrappedSaltBytes + 2) / 3) * 4)
                    return;
                byte[] plain = CurrentUserDataProtection.Transform(
                    Convert.FromBase64String(salt[SaltPrefix.Length..]), false, SaltPurpose, MaxWrappedSaltBytes);
                try { loaded.Salt = Encoding.UTF8.GetString(plain); }
                finally { CryptographicOperations.ZeroMemory(plain); }
                if (loaded.Salt.Length is < 8 or > 64) return;
                _protectedSalt = salt;
            }
            else if (salt.Length is < 8 or > 64) return;
            // A corrupt or edited local file must not inject arbitrary keys,
            // non-finite weights, or an unbounded number of outcomes.
            loaded.Arms = loaded.Arms.Where(pair => pair.Key.Length == 24 && pair.Key.All(Uri.IsHexDigit)
                && pair.Value is { } arm && double.IsFinite(arm.Alpha) && double.IsFinite(arm.Beta)
                && arm.Alpha is >= 1 and <= MaxEffectiveObservations
                && arm.Beta is >= 1 and <= MaxEffectiveObservations
                && double.IsFinite(arm.AvgThroughputBps) && arm.AvgThroughputBps >= 0
                && double.IsFinite(arm.ThroughputWeight) && arm.ThroughputWeight is >= 0 and <= 30
                && double.IsFinite(arm.ChangeEvidence) && arm.ChangeEvidence is >= 0 and < 1.6
                && arm.UpdatedUnixMs >= 0 && arm.UpdatedUnixMs <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                .OrderByDescending(pair => pair.Value.UpdatedUnixMs).Take(MaxArms)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            // Legacy snapshots have a rate but no confidence field. Treat it as one observation.
            foreach (string key in loaded.Arms.Keys.ToArray())
            {
                var arm = loaded.Arms[key];
                if (arm.ThroughputWeight == 0 && arm.AvgThroughputBps > 0)
                    loaded.Arms[key] = arm with { ThroughputWeight = 1 };
            }
            loaded.Receipts = (loaded.Receipts ?? new()).Where(pair => pair.Key.Length == 24 && pair.Key.All(Uri.IsHexDigit)
                && pair.Value >= 0 && pair.Value <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                .OrderByDescending(pair => pair.Value).Take(1024).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            _state = loaded;
            _persistenceBlocked = false;
        }
        catch { }
    }

    private void SaveToDiskLocked()
    {
        if (_persistenceBlocked || string.IsNullOrWhiteSpace(_persistencePath)) return;
        try
        {
            string salt = _state.Salt;
            if (OperatingSystem.IsWindows())
            {
                // Reuse the protected salt for subsequent snapshots; no DPAPI
                // round trip per receipt. Existing legacy hashes remain valid.
                salt = _protectedSalt ??= SaltPrefix + Convert.ToBase64String(
                    CurrentUserDataProtection.Transform(Encoding.UTF8.GetBytes(salt), true, SaltPurpose, MaxWrappedSaltBytes));
            }
            var snapshot = new PersistedState { Salt = salt, Arms = _state.Arms, Receipts = _state.Receipts };
            string? dir = Path.GetDirectoryName(_persistencePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // A unique, exclusively created sibling avoids truncating a stale
            // temporary file (or another instance's in-flight snapshot).
            string tmp = _persistencePath + ".tmp-" + Guid.NewGuid().ToString("N");
            bool created = false;
            try
            {
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    JsonSerializer.Serialize(stream, snapshot, LearnerJson.Default.PersistedState);
                }
                File.Move(tmp, _persistencePath, overwrite: true);
                created = false;
            }
            finally
            {
                if (created)
                    try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch { }
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(OnlineLearner.PersistedState))] internal partial class LearnerJson : System.Text.Json.Serialization.JsonSerializerContext { }
