using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Audio.Effects;

/// <summary>
/// A prepared audio-thread-owned DSP instance. Implementations must not allocate,
/// block, perform I/O, or touch UI state in Process. Reset is called while stopped.
/// </summary>
public interface IAudioProcessor
{
    /// <summary>Transform an interleaved block on the audio thread.</summary>
    void Process(Span<float> interleavedSamples);
    /// <summary>Clear any envelope, delay, or filter state before a new render.</summary>
    void Reset();
    /// <summary>True when a cleared block stays silent and leaves the processor state unchanged.</summary>
    // Unknown processors may generate audio even before their first input.
    bool CanSkipSilence => false;
    // Maximum zero-input drain before the processor guarantees empty state.
    long TailFrames => 0;
    // Only skip unobserved silence: analyzers must first render audible tails.
    void AdvanceSilence(long frames) => Reset();
    // Invoked only on the audio thread, after the old callback has completed.
    void CopyStateFrom(IAudioProcessor previous) { }
}

/// <summary>Control-thread factory. Future DSP adapters are constructed outside callbacks.</summary>
public interface IAudioEffectFactory
{
    /// <summary>Create a fresh processor for a description and output format.</summary>
    IAudioProcessor Create(EffectSpec description, PcmFormat format);
}

/// <summary>Maps built-in effect descriptions to prepared DSP processors.</summary>
public sealed class BuiltInEffectFactory : IAudioEffectFactory
{
    public static BuiltInEffectFactory Shared { get; } = new();

    // Explicit opt-in: these processors contain only immutable settings.
    // Even a fixed-gain normalizer has a preparation-time setter.
    internal static bool CanShare(IAudioProcessor[] chain)
    {
        foreach (var effect in chain)
            if (!IsStateless(effect)) return false;
        return true;
    }

    internal static bool IsStateless(IAudioProcessor effect) =>
        effect is GainProcessor or HardLimiterProcessor or DistortionProcessor;

    /// <summary>Construct the requested processor outside the audio callback.</summary>
    public IAudioProcessor Create(EffectSpec description, PcmFormat format) => description.Kind switch
    {
        EffectKind.Gain => new GainProcessor(description.Value),
        EffectKind.HardLimiter => new HardLimiterProcessor(description.Value),
        EffectKind.Compressor => new CompressorProcessor(description, format),
        EffectKind.Limiter => new LimiterProcessor(description, format),
        EffectKind.Normalizer => new PeakNormalizerProcessor(description.Value),
        EffectKind.NoiseReduction => new NoiseReductionProcessor(description, format),
        EffectKind.Amplifier => new GainProcessor((float)Math.Pow(10, description.Value / 20d)),
        EffectKind.Reverb => new ReverbProcessor(description, format),
        EffectKind.Echo => new EchoProcessor(description, format),
        EffectKind.Distortion => new DistortionProcessor(description),
        _ => throw new NotSupportedException($"Unsupported effect: {description.Kind}")
    };

    private sealed class GainProcessor(float gain) : IAudioProcessor
    {
        public bool CanSkipSilence => true;

        /// <summary>Apply a constant linear gain to each sample.</summary>
        public void Process(Span<float> samples) => AudioBlock.Scale(samples, gain);
        public void Reset() { }
    }

    private sealed class HardLimiterProcessor(float ceiling) : IAudioProcessor
    {
        public bool CanSkipSilence => true;

        /// <summary>Clip each sample independently to a fixed amplitude ceiling.</summary>
        public void Process(Span<float> samples) => AudioBlock.Clip(samples, ceiling);
        public void Reset() { }
    }
}
