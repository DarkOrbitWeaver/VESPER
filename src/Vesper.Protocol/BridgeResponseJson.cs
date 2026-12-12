using System.Text.Json.Serialization;

namespace Vesper.Engine;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BridgeResponse))]
internal sealed partial class BridgeResponseJson : JsonSerializerContext { }
