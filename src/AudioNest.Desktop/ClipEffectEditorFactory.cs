using AudioNest.Domain;

namespace AudioNest.Desktop;

/// <summary>Explicit, AOT-safe editor registration; pair new entries with typed XAML templates.</summary>
public static class ClipEffectEditorFactory
{
    /// <summary>Choose the typed editor matching an effect description's kind.</summary>
    public static ClipEffectEditorViewModel Create(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false) => spec.Kind switch
    {
        EffectKind.Gain => new GainEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.HardLimiter or EffectKind.Limiter => new LimiterEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Compressor => new CompressorEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Normalizer => new NormalizerEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.NoiseReduction or EffectKind.RNNoise => new NoiseReductionEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Amplifier => new AmplifierEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Reverb => new ReverbEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Echo => new EchoEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Distortion => new DistortionEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Plugin => new PluginEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Package => new PackageEffectEditorViewModel(owner, clip, index, spec, isTrack),
        _ => throw new NotSupportedException($"No clip editor registered for {spec.Kind}.")
    };
}
