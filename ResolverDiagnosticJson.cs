using System.Text.Json.Serialization;
using Vesper.MediaResolver.Core;

namespace VESPER;

internal sealed record ResolverDecisionTrace(DiscoveryDecision Decision, Guid? RequestId);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ResolverDecisionTrace))]
internal partial class ResolverDiagnosticJson : JsonSerializerContext { }
