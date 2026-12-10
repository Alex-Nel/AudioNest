using System.Text.Json.Serialization;

namespace AudioNest.Persistence;

/// <summary>Source-generated JSON metadata for AOT-safe effect package serialization.</summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EffectPackageDocument))]
internal partial class EffectPackageJson : JsonSerializerContext;
