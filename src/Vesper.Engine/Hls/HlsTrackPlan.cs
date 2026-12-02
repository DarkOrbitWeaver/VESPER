using System.Text.Json;

namespace Vesper.Engine;

/// <summary>Preserve a discovered single HLS rendition's track selection. Clip endpoints
/// remain at the top level, so existing media range readers can still read them.</summary>
public static class HlsTrackPlan
{
    internal const string Muxed = """{"Version":1,"Tracks":"av"}""";
    internal const string Audio = """{"Version":1,"Tracks":"a"}""";
    internal const string Video = """{"Version":1,"Tracks":"v"}""";

    public static string Encode(bool video, MediaTimeRange? range) => Encode(true, video, range);

    public static string Encode(bool audio, bool video, MediaTimeRange? range)
    {
        if (!audio && !video) throw new ArgumentException("A track selection must include media.");
        return range is null ? audio ? video ? Muxed : Audio : Video
            : EngineJson.Encode(new Document(1, audio ? video ? "av" : "a" : "v", range.StartSeconds, range.EndSeconds));
    }

    internal sealed record Document(int Version, string Tracks, double? StartSeconds, double? EndSeconds);

    internal readonly record struct Selection(bool RequireAudio, bool RequireVideo, bool AudioOnly, MediaTimeRange? Range)
    {
        public bool Explicit => RequireVideo || AudioOnly;
        private bool VideoOnly => RequireVideo && !RequireAudio;
        public string Extension(bool mp4) => !mp4 ? ".ts" : AudioOnly ? ".m4a" : ".mp4";

        public void VerifyInitialization(FragmentedMp4 mp4)
        {
            if (RequireAudio && !mp4.HasAudio || RequireVideo && !mp4.HasVideo || AudioOnly && mp4.HasVideo || VideoOnly && mp4.HasAudio)
                throw new MediaContainerException("The initialization contradicts the selected audio/video tracks. No media segments were fetched.");
        }

        public void Finish(FragmentedMp4? mp4, TransportStreamValidator? ts)
        {
            if ((mp4 is null) == (ts is null)) throw new MediaContainerException("Missing container validation state.");
            if (AudioOnly && (mp4?.HasVideo == true || ts?.HasVideo == true))
                throw new MediaContainerException("The selected audio-only rendition contains a video track.");
            if (VideoOnly && mp4?.HasAudio == true)
                throw new MediaContainerException("The selected video-only rendition contains an audio track.");
            mp4?.Finish(RequireAudio, RequireVideo);
            ts?.Finish(RequireAudio, RequireVideo);
        }
    }

    internal static bool TryRead(string? json, bool discovered, out Selection plan)
    {
        plan = new Selection(discovered, false, false, null); // saved untyped jobs: keep their old audio policy
        if (json is null) return true;
        if (json.Length > 1024) return false;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() is < 1 or > 4) return false;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in root.EnumerateObject())
                if (field.Name is not ("Tracks" or "Version" or "StartSeconds" or "EndSeconds") || !names.Add(field.Name)) return false;
            if (root.TryGetProperty("Version", out var v) && (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int n) || n != 1)) return false;
            if (root.TryGetProperty("Tracks", out var role))
            {
                if (!names.Contains("Version") || role.ValueKind != JsonValueKind.String || role.GetString() is not ("a" or "av" or "v")) return false;
                plan = new(role.GetString() != "v", role.GetString() != "a", role.GetString() == "a", null);
                if (names.Count == 2) return true;
            }
            if (!names.Contains("StartSeconds") || !names.Contains("EndSeconds") || !MediaTimeRange.TryParse(json, out var range)) return false;
            plan = plan with { Range = range };
            return true;
        }
        catch (JsonException) { return false; }
    }
}
