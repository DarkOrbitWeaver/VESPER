using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vesper.Engine;

// Preserve the existing persisted JSON contract, including property casing and null handling.
// Bounded readers retain their original validation depth; trusted plan generation uses defaults.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(DashDownloadPlan))]
[JsonSerializable(typeof(MediaMergePlan))]
[JsonSerializable(typeof(MediaMergeMetadata))]
[JsonSerializable(typeof(MergeMediaSource))]
[JsonSerializable(typeof(HlsWebVttPlan))]
[JsonSerializable(typeof(string[]))]
internal partial class MediaPlanJson : JsonSerializerContext
{
    internal static MediaPlanJson Read12 { get; } = new(new JsonSerializerOptions { MaxDepth = 12 });
    internal static MediaPlanJson Read8 { get; } = new(new JsonSerializerOptions { MaxDepth = 8 });
}
