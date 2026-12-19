using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Audio.Effects;

/// <summary>Control-thread preparation contract, never analyzed in the callback.</summary>
public interface IPeakNormalizer : IAudioProcessor
{
    /// <summary>Set the peak measured upstream during render-plan preparation.</summary>
    void SetInputPeak(double peak);
}

/// <summary>Fixed gain based on an offline peak measurement; no callback analysis.</summary>
internal sealed class PeakNormalizerProcessor(float target) : IPeakNormalizer
{
    // Preparation measures the entire upstream signal once; Process only applies its fixed gain.
    private double _gain = 1;
    public bool CanSkipSilence => true;
    public void SetInputPeak(double peak) => _gain = peak > 0 ? target / peak : 1;

    /// <summary>Scale samples by the gain computed from the prepared input peak.</summary>
    public void Process(Span<float> samples) => AudioBlock.Normalize(samples, _gain);
    public void Reset() { }
    public void AdvanceSilence(long frames) { }
}

/// <summary>Stereo-linked peak compressor, smoothed gain reduction in dB.
/// No lookahead, latency, tail, allocation, or per-block envelope resets.</summary>
internal sealed class CompressorProcessor : IAudioProcessor
{
    private readonly EffectSpec _spec;
    private readonly int _channels;
    private readonly double _attack;
    private readonly double _release;
    private double _reductionDb;

    public bool CanSkipSilence => _reductionDb == 0 ||
        (double.IsFinite(_reductionDb) && _release * _reductionDb == _reductionDb);
    
    /// <summary>Precompute attack and release smoothing at the output sample rate.</summary>
    public CompressorProcessor(EffectSpec spec, PcmFormat format)
    {
        _spec = spec;
        _channels = format.Channels;
        _attack = Math.Exp(-1 / (spec.AttackMs * 0.001 * format.SampleRate));
        _release = Math.Exp(-1 / (spec.ReleaseMs * 0.001 * format.SampleRate));
    }

    /// <summary>Apply a shared, smoothed gain reduction to each frame's channels.</summary>
    public void Process(Span<float> samples)
    {
        // Silence always targets zero reduction. The gain need not be
        // converted back to amplitude until there is a sample to scale.
        if (double.IsFinite(_reductionDb) && AudioBlock.IsSilent(samples))
        {
            AudioBlock.AdvanceEnvelope(ref _reductionDb, -0d, _release, samples.Length / _channels);
            return;
        }

        for (var frame = 0; frame < samples.Length; frame += _channels)
        {
            var peak = 0d;
            for (var ch = 0; ch < _channels; ch++) peak = Math.Max(peak, Math.Abs(samples[frame + ch]));

            // One envelope drives every channel to avoid shifting the stereo image.
            var level = 20 * Math.Log10(Math.Max(peak, 1e-30));
            var over = Math.Max(0, level - _spec.Value);
            var target = -over * (1 - 1 / _spec.Ratio);
            var coefficient = target < _reductionDb ? _attack : _release;
            _reductionDb = target + coefficient * (_reductionDb - target);
            var gain = Math.Pow(10, (_reductionDb + _spec.MakeupDb) / 20);
            for (var ch = 0; ch < _channels; ch++) samples[frame + ch] *= (float)gain;
        }
    }

    /// <summary>Return the gain-reduction envelope to its neutral state.</summary>
    public void Reset() => _reductionDb = 0;
    /// <summary>Decay the envelope over a skipped silent interval.</summary>
    public void AdvanceSilence(long frames) => _reductionDb *= Math.Pow(_release, frames);
    /// <summary>Carry the envelope across an unchanged live effect handoff.</summary>
    public void CopyStateFrom(IAudioProcessor previous)
    {
        if (previous is CompressorProcessor compressor) _reductionDb = compressor._reductionDb;
    }
}

/// <summary>Zero-lookahead, stereo-linked peak limiter: instantaneous attenuation
/// to the ceiling and exponential recovery. The legacy clipper remains separate.</summary>
internal sealed class LimiterProcessor : IAudioProcessor
{
    private readonly float _ceiling;
    private readonly int _channels;
    private readonly double _release;
    private double _gain = 1;

    public bool CanSkipSilence => _gain == 1 || 1 + _release * (_gain - 1) == _gain;

    /// <summary>Prepare the ceiling and recovery rate for frame-by-frame limiting.</summary>
    public LimiterProcessor(EffectSpec spec, PcmFormat format)
    {
        _ceiling = spec.Value;
        _channels = format.Channels;
        _release = Math.Exp(-1 / (spec.ReleaseMs * 0.001 * format.SampleRate));
    }

    /// <summary>Limit peaks immediately while smoothing only the gain recovery.</summary>
    public void Process(Span<float> samples)
    {
        // At unity an entire in-range block leaves the envelope unchanged.
        // During release every frame must still advance the original recurrence.
        if (_gain == 1)
        {
            if (AudioBlock.WithinCeiling(samples, _ceiling)) return;
        }
        else if (AudioBlock.IsSilent(samples))
        {
            AudioBlock.AdvanceEnvelope(ref _gain, 1, _release, samples.Length / _channels);
            return;
        }

        for (var frame = 0; frame < samples.Length; frame += _channels)
        {
            var peak = 0d;
            for (var ch = 0; ch < _channels; ch++) peak = Math.Max(peak, Math.Abs(samples[frame + ch]));
            var required = peak > _ceiling ? _ceiling / peak : 1;

            // Attenuate immediately; only recovery is smoothed, so no lookahead buffer is needed.
            _gain = Math.Min(required, 1 + _release * (_gain - 1));
            for (var ch = 0; ch < _channels; ch++) samples[frame + ch] *= (float)_gain;
        }
    }

    /// <summary>Restore unity gain before a new playback run.</summary>
    public void Reset() => _gain = 1;
    /// <summary>Recover toward unity across a skipped silent gap.</summary>
    public void AdvanceSilence(long frames) => _gain = 1 + Math.Pow(_release, frames) * (_gain - 1);
    /// <summary>Preserve the current gain across an unchanged live effect handoff.</summary>
    public void CopyStateFrom(IAudioProcessor previous)
    {
        if (previous is LimiterProcessor limiter) _gain = limiter._gain;
    }
}
