using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vesper.Intelligence;

/// <summary>
/// Bounded local route-health estimates with a decaying Beta-Bernoulli UCB posterior.
/// </summary>
public sealed partial class OnlineLearner
{
    private const int MaxArms = 512;
    private const double HalfLifeHours = 168.0; // 7-day exponential half-life so site changes heal automatically
    private const double MaxEffectiveObservations = 32.0;

    public sealed record ArmPosterior(double Alpha, double Beta, double AvgThroughputBps, long UpdatedUnixMs)
    {
        public double Mean => Alpha / (Alpha + Beta);
        public double Variance => (Alpha * Beta) / (Math.Pow(Alpha + Beta, 2) * (Alpha + Beta + 1));
        public double UcbScore(double exploration = 1.25) => Mean + exploration * Math.Sqrt(Variance);
    }

    [JsonSerializable(typeof(PersistedState))]
    internal sealed partial class LearnerJson : JsonSerializerContext;

    internal sealed class PersistedState
    {
        public string Salt { get; set; } = Guid.NewGuid().ToString("N");
        public Dictionary<string, ArmPosterior> Arms { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, long> Receipts { get; set; } = new(StringComparer.Ordinal);
    }

    private readonly object _gate = new();
    private readonly string? _persistencePath;
    private PersistedState _state = new();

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
                foreach (string oldest in _state.Receipts.OrderBy(pair => pair.Value).Take(Math.Max(0, _state.Receipts.Count - 1024)).Select(pair => pair.Key).ToArray()) _state.Receipts.Remove(oldest);
            }
            ArmPosterior decayed = GetDecayedLocked(key, ts);
            double alpha = decayed.Alpha + (succeeded ? 1.0 : 0.0);
            double beta = decayed.Beta + (succeeded ? 0.0 : 1.0);
            double total = alpha + beta;
            if (total > MaxEffectiveObservations)
            {
                // Compress observations, not the Beta(1,1) prior. The
                // posterior remains bounded even when every outcome agrees.
                double scale = (MaxEffectiveObservations - 2) / (total - 2);
                alpha = 1.0 + (alpha - 1.0) * scale;
                beta = 1.0 + (beta - 1.0) * scale;
            }
            double speed = succeeded && double.IsFinite(bytesPerSecond) && bytesPerSecond > 0
                ? (decayed.AvgThroughputBps > 0 ? decayed.AvgThroughputBps * 0.65 + bytesPerSecond * 0.35 : bytesPerSecond)
                : decayed.AvgThroughputBps;

            _state.Arms[key] = new ArmPosterior(alpha, beta, speed, ts);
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
                double throughputBonus = arm.AvgThroughputBps > 0 ? Math.Min(0.12, Math.Log10(1 + arm.AvgThroughputBps / 1_000_000.0) * 0.06) : 0;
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
        return new ArmPosterior(alpha, beta, prior.AvgThroughputBps * decay, nowMs);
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
        try
        {
            FileInfo info = new(_persistencePath);
            if (info.Length is <= 0 or > 1024 * 1024) return;
            var loaded = JsonSerializer.Deserialize(File.ReadAllText(_persistencePath, Encoding.UTF8), LearnerJson.Default.PersistedState);
            if (loaded is not { Salt.Length: >= 8 and <= 64 } || loaded.Arms is null)
                return;
            // A corrupt or edited local file must not inject arbitrary keys,
            // non-finite weights, or an unbounded number of outcomes.
            loaded.Arms = loaded.Arms.Where(pair => pair.Key.Length == 24 && pair.Key.All(Uri.IsHexDigit)
                && pair.Value is { } arm && double.IsFinite(arm.Alpha) && double.IsFinite(arm.Beta)
                && arm.Alpha is >= 1 and <= MaxEffectiveObservations
                && arm.Beta is >= 1 and <= MaxEffectiveObservations
                && double.IsFinite(arm.AvgThroughputBps) && arm.AvgThroughputBps >= 0
                && arm.UpdatedUnixMs >= 0 && arm.UpdatedUnixMs <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                .OrderByDescending(pair => pair.Value.UpdatedUnixMs).Take(MaxArms)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            loaded.Receipts = (loaded.Receipts ?? new()).Where(pair => pair.Key.Length == 24 && pair.Key.All(Uri.IsHexDigit)
                && pair.Value >= 0 && pair.Value <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                .OrderByDescending(pair => pair.Value).Take(1024).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            _state = loaded;
        }
        catch { }
    }

    private void SaveToDiskLocked()
    {
        if (string.IsNullOrWhiteSpace(_persistencePath)) return;
        try
        {
            string? dir = Path.GetDirectoryName(_persistencePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = _persistencePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, LearnerJson.Default.PersistedState), Encoding.UTF8);
            File.Move(tmp, _persistencePath, overwrite: true);
        }
        catch { }
    }
}
