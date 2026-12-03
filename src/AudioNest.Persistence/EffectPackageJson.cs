using System.Text.Json.Serialization;

namespace AudioNest.Persistence;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EffectPackageDocument))]
internal partial class EffectPackageJson : JsonSerializerContext;
