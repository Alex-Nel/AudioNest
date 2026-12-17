namespace AudioNest.Domain;

/// <summary>Serialized effect identities; the package kind wraps an ordered child chain.</summary>
// Append new identities so older readers reject RNNoise rather than silently rendering Multiband.
public enum EffectKind { Gain, HardLimiter, Compressor, Limiter, Normalizer, NoiseReduction, Amplifier, Reverb, Echo, Distortion, Plugin, Package, RNNoise }

/// <summary>
/// Ordered, serializable settings, not a live DSP instance or native plugin object.
/// Value's units depend on Kind; BuiltInEffects supplies defaults and AudioProject validates ranges.
/// </summary>
public sealed record EffectSpec(EffectKind Kind, float Value, bool Bypassed = false,
    float Ratio = 4, float AttackMs = 10, float ReleaseMs = 100, float MakeupDb = 0, float ReductionDb = 12,
    float Mix = 0.25f, float Feedback = 0.35f, float Damping = 0.5f, float OutputDb = -6, PluginSpec? Plugin = null,
    AppliedEffectPackage? Package = null);
