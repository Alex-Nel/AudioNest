using AudioNest.Domain;
using AudioNest.Hardware;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace AudioNest.Audio.Effects;

/// <summary>
/// Causal, frequency-selective downward expansion: complementary bands use
/// stereo-linked soft suppression below a manually adjustable noise floor.
/// No learned profile, FFT latency, queued tail, callback allocation, or I/O.
/// </summary>
internal sealed class NoiseReductionProcessor : IAudioProcessor
{
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly int _bands;
    private readonly double[] _coefficients;
    private double[] _lowpasses;
    private readonly double[] _noisePowers;
    private double[] _gains;
    private readonly double _minimumGain;
    private readonly double _attack;
    private readonly double _release;
    private readonly bool _transparent;
    private bool _settled;

    public bool CanSkipSilence => _transparent || _settled;

    /// <summary>Build frequency bands and smoothing coefficients from the noise-floor settings.</summary>
    public NoiseReductionProcessor(EffectSpec spec, PcmFormat format)
    {
        format.Validate();
        _channels = format.Channels;
        _sampleRate = format.SampleRate;
        var nyquist = format.SampleRate / 2d;

        // Use only cutoff frequencies comfortably below Nyquist for this sample rate.
        var cuts = new[] { 80d, 250d, 800d, 2500d, 7000d }.Where(f => f < nyquist * 0.8).ToArray();
        _bands = cuts.Length + 1;
        _coefficients = cuts.Select(f => Math.Exp(-2 * Math.PI * f / format.SampleRate)).ToArray();
        _lowpasses = new double[cuts.Length * _channels];
        _noisePowers = new double[_bands];
        _gains = new double[_bands];
        var noisePower = Math.Pow(10, spec.Value / 10d);

        // Spread the overall noise estimate among bands according to bandwidth.
        for (var band = 0; band < _bands; band++)
        {
            var low = band == 0 ? 0 : cuts[band - 1];
            var high = band == cuts.Length ? nyquist : cuts[band];
            _noisePowers[band] = noisePower * (high - low) / nyquist;
        }

        _minimumGain = Math.Pow(10, -spec.ReductionDb / 20d);
        _attack = Math.Exp(-1 / (spec.AttackMs * 0.001 * format.SampleRate));
        _release = Math.Exp(-1 / (spec.ReleaseMs * 0.001 * format.SampleRate));
        _transparent = spec.ReductionDb == 0;
        
        Reset();
    }

    /// <summary>Split each frame into bands, estimate linked suppression, and recombine.</summary>
    public void Process(Span<float> samples)
    {
        if (_transparent) return;
        if (AudioBlock.IsSilent(samples))
        {
            if (!_settled) ProcessSilence(samples.Length / _channels);
            return;
        }

        if (_channels == 2 && Vector128.IsHardwareAccelerated) ProcessStereo(samples);
        else ProcessScalar(samples);
    }

    // Silent frames produce no filter tail and every band's detector sees
    // zero. Advance each independent state only until it stops changing.
    // Keep the final values, including subnormals, for the next signal.
    private void ProcessSilence(int frames)
    {
        // Use non-short-circuiting &= so every filter and gain advances.
        var settled = true;
        for (var cut = 0; cut < _coefficients.Length; cut++)
            for (var ch = 0; ch < _channels; ch++)
                settled &= AudioBlock.AdvanceEnvelope(ref _lowpasses[cut * _channels + ch], 0, _coefficients[cut], frames);

        for (var band = 0; band < _bands; band++)
        {
            var desired = DesiredGain(band, 0);
            var coefficient = desired > _gains[band] ? _attack : _release;
            settled &= AudioBlock.AdvanceEnvelope(ref _gains[band], desired, coefficient, frames);
        }
        _settled = settled;
    }

    internal void ProcessScalar(Span<float> samples)
    {
        _settled = false;

        // At most six bands and two channels; allocated once per invocation on
        // the stack, never once per frame or on the managed heap.
        Span<double> bands = stackalloc double[12];

        for (var frame = 0; frame < samples.Length; frame += _channels)
        {
            var silence = true;

            for (var ch = 0; ch < _channels; ch++)
            {
                double input = samples[frame + ch];
                if (input != 0) silence = false;
                var previous = 0d;

                // Differences of lowpasses form complementary bands, plus the high-frequency remainder.
                for (var cut = 0; cut < _coefficients.Length; cut++)
                {
                    var index = cut * _channels + ch;
                    var low = input + _coefficients[cut] * (_lowpasses[index] - input);
                    _lowpasses[index] = low;
                    bands[index] = low - previous;
                    previous = low;
                }
                
                bands[(_bands - 1) * _channels + ch] = input - previous;
            }

            for (var band = 0; band < _bands; band++)
            {
                // Stereo-linked suppression with smoothed per-band gains, rather than a hard noise gate.
                var peak = 0d;
                if (!silence)
                    for (var ch = 0; ch < _channels; ch++) peak = Math.Max(peak, Math.Abs(bands[band * _channels + ch]));
                UpdateGain(band, peak);
            }

            // Recombine only non-silent input, preventing filter state from printing into gaps.
            for (var ch = 0; ch < _channels; ch++)
            {
                var output = 0d;
                if (!silence)
                    for (var band = 0; band < _bands; band++) output += bands[band * _channels + ch] * _gains[band];
                // Do not print filter ringing into silent gaps or extend clips.
                samples[frame + ch] = (float)output;
            }
        }
    }

    // Pair the two channels, never successive frames. Filter state stays in
    // the same interleaved layout used by reset, silence and live handoff.
    private void ProcessStereo(Span<float> samples)
    {
        _settled = false;
        var states = MemoryMarshal.Cast<double, Vector128<double>>(_lowpasses.AsSpan());
        for (var frame = 0; frame < samples.Length; frame += 2)
        {
            var input = Vector128.Create((double)samples[frame], samples[frame + 1]);
            var silence = input == Vector128<double>.Zero;
            var previous = Vector128<double>.Zero;
            var output = Vector128<double>.Zero;
            for (var band = 0; band < _bands; band++)
            {
                var low = input;
                if (band < states.Length)
                {
                    low = input + _coefficients[band] * (states[band] - input);
                    states[band] = low;
                }
                var pair = low - previous;
                previous = low;
                var peak = silence ? 0 : Math.Max(Math.Abs(pair[0]), Math.Abs(pair[1]));
                var gain = UpdateGain(band, peak);
                if (!silence) output += pair * gain;
            }
            samples[frame] = (float)output[0];
            samples[frame + 1] = (float)output[1];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double DesiredGain(int band, double peak) =>
        Math.Sqrt(Math.Max(_minimumGain * _minimumGain, 1 - _noisePowers[band] / Math.Max(peak * peak, 1e-30)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double UpdateGain(int band, double peak)
    {
        var desired = DesiredGain(band, peak);
        var coefficient = desired > _gains[band] ? _attack : _release;
        return _gains[band] = desired + coefficient * (_gains[band] - desired);
    }

    /// <summary>Clear filter memory and start every band's gain at maximum suppression.</summary>
    public void Reset()
    {
        Array.Clear(_lowpasses);
        Array.Fill(_gains, _minimumGain);
        _settled = true;
    }

    /// <summary>Decay filter and gain state over an unrendered silent interval.</summary>
    public void AdvanceSilence(long frames)
    {
        if (frames <= 0 || _transparent) return;

        _settled = false;
        for (var cut = 0; cut < _coefficients.Length; cut++)
        {
            var decay = Math.Pow(_coefficients[cut], frames);
            for (var ch = 0; ch < _channels; ch++) _lowpasses[cut * _channels + ch] *= decay;
        }

        var release = Math.Pow(_release, frames);
        for (var band = 0; band < _bands; band++)
            _gains[band] = _minimumGain + release * (_gains[band] - _minimumGain);
    }

    /// <summary>Continue filter and envelope state across a compatible live graph update.</summary>
    public void CopyStateFrom(IAudioProcessor previous)
    {
        if (previous is not NoiseReductionProcessor noise || noise._sampleRate != _sampleRate || noise._channels != _channels) return;
        Array.Copy(noise._lowpasses, _lowpasses, _lowpasses.Length);
        Array.Copy(noise._gains, _gains, _gains.Length);
        // A compatible format alone does not guarantee identical settings.
        _settled = false;
    }

    // Live handoffs have already matched the format and exact settings.
    // Keep the settled flag with its filter memory and per-band envelopes.
    internal void ExchangeState(IAudioProcessor previous)
    {
        if (previous is not NoiseReductionProcessor old || old._sampleRate != _sampleRate || old._channels != _channels) return;
        (_lowpasses, old._lowpasses) = (old._lowpasses, _lowpasses);
        (_gains, old._gains) = (old._gains, _gains);
        (_settled, old._settled) = (old._settled, _settled);
    }
}
