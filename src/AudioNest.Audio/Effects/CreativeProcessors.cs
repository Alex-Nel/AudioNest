using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Audio.Effects;

/// <summary>Bounded, preallocated delay state shared by echo and algorithmic reverb.
/// Clip effects are bounded by the clip; track tails are bounded by the project.</summary>
internal abstract class DelayEffectProcessor : IAudioProcessor
{
    private readonly EffectSpec _spec;
    private readonly PcmFormat _format;
    private long _silentFrames;
    private bool _empty = true;
    protected int Channels => _format.Channels;

    /// <summary>Set the maximum audible tail and retain the effect's channel format.</summary>
    protected DelayEffectProcessor(EffectSpec spec, PcmFormat format, double tailSeconds)
    {
        format.Validate();
        _spec = spec;
        _format = format;
        TailFrames = spec.Mix == 0 ? 0 : (long)Math.Ceiling(tailSeconds * format.SampleRate);
    }

    public long TailFrames { get; }
    public bool CanSkipSilence => _empty;

    /// <summary>Mix dry and wet frames until the delay tail expires.</summary>
    public void Process(Span<float> samples)
    {
        if (_spec.Mix == 0 || (_empty && AudioBlock.IsSilent(samples))) return;

        for (var frame = 0; frame < samples.Length; frame += Channels)
        {
            var silent = true;
            for (var ch = 0; ch < Channels; ch++)
                if (samples[frame + ch] != 0) silent = false;
            if (!silent)
            {
                _silentFrames = 0;
                _empty = false;
            }
            else if (_empty) continue;
            else if (++_silentFrames > TailFrames)
            {
                // The bounded tail has drained; discard internal delay state.
                Reset();
                continue;
            }

            for (var ch = 0; ch < Channels; ch++)
            {
                var dry = samples[frame + ch];
                var wet = Tick(dry, ch);
                samples[frame + ch] = dry * (1 - _spec.Mix) + wet * _spec.Mix;
            }

            NextFrame();
        }
    }

    // Subclasses implement one channel's delay step and advance shared frame positions.
    protected abstract float Tick(float input, int channel);
    protected abstract void NextFrame();
    protected abstract void ClearBuffers();
    protected abstract void TransferBuffers(DelayEffectProcessor previous, bool exchange);

    /// <summary>Clear the delay buffers and forget any pending tail.</summary>
    public void Reset()
    {
        // New rings are zero-initialized. An already drained delay has also
        // been cleared, so preparing a graph need not write the rings again.
        if (_empty) return;
        ClearBuffers();
        _silentFrames = 0;
        _empty = true;
    }

    /// <summary>Advance feedback through a short skipped gap, or discard an expired tail.</summary>
    public void AdvanceSilence(long frames)
    {
        if (frames <= 0 || _empty || _spec.Mix == 0) return;

        if (frames > TailFrames - _silentFrames)
        {
            Reset();
            return;
        }

        // Short gaps still evolve the feedback state; long gaps can discard a fully drained tail.
        Span<float> silence = stackalloc float[256];
        while (frames > 0)
        {
            var count = (int)Math.Min(frames, silence.Length / Channels);
            var block = silence[..(count * Channels)];
            block.Clear();
            Process(block);
            frames -= count;
        }
    }

    /// <summary>Independent renders need a copy so both processors can continue.</summary>
    public void CopyStateFrom(IAudioProcessor previous)
    {
        if (previous is not DelayEffectProcessor old || old.GetType() != GetType() ||
            old._format != _format || old._spec != _spec) return;
        if (old._empty)
        {
            Reset();
            return;
        }

        TransferBuffers(old, exchange: false);
        _silentFrames = old._silentFrames;
        _empty = false;
    }

    // Only the transport can retire a live processor. Exchange the entire
    // delay state, including its tail clock, without sharing writable rings.
    internal void ExchangeState(IAudioProcessor previous)
    {
        if (previous is not DelayEffectProcessor old || old.GetType() != GetType() ||
            !ReferenceEquals(_spec, old._spec) || _format != old._format) return;
        if (_empty && old._empty) return;
        TransferBuffers(old, exchange: true);
        (_silentFrames, old._silentFrames) = (old._silentFrames, _silentFrames);
        (_empty, old._empty) = (old._empty, _empty);
    }
}

/// <summary>Same-channel feedback delay. Feedback is capped below unity and
/// zero-input tails are cut after at most 30 seconds.</summary>
internal sealed class EchoProcessor : DelayEffectProcessor
{
    private float[] _delay;
    private readonly float _feedback;
    private int _position;

    /// <summary>Bound the echo tail by feedback decay or a 30-second maximum.</summary>
    private static double TailSeconds(EffectSpec spec)
    {
        // Stop after feedback falls below -80 dB, with a hard cap for predictable preparation cost.
        var repeats = spec.Feedback == 0 ? 1 : 1 + Math.Ceiling(Math.Log(0.0001) / Math.Log(spec.Feedback));
        return Math.Min(30, spec.Value / 1000d * repeats);
    }

    /// <summary>Allocate an interleaved ring buffer for the requested delay time.</summary>
    public EchoProcessor(EffectSpec spec, PcmFormat format) : base(spec, format, TailSeconds(spec))
    {
        _delay = new float[Math.Max(1, (int)Math.Round(spec.Value * format.SampleRate / 1000d)) * format.Channels];
        _feedback = spec.Feedback;
    }

    /// <summary>Read the delayed sample and write new input plus its feedback.</summary>
    protected override float Tick(float input, int channel)
    {
        var delayed = _delay[_position + channel];
        _delay[_position + channel] = input + delayed * _feedback;
        return delayed;
    }

    /// <summary>Advance the ring buffer by one interleaved frame.</summary>
    protected override void NextFrame()
    {
        _position += Channels;
        if (_position == _delay.Length) _position = 0;
    }

    /// <summary>Erase the echo memory and rewind its write position.</summary>
    protected override void ClearBuffers()
    {
        Array.Clear(_delay);
        _position = 0;
    }

    protected override void TransferBuffers(DelayEffectProcessor previous, bool exchange)
    {
        var old = (EchoProcessor)previous;
        if (exchange)
        {
            (_delay, old._delay) = (old._delay, _delay);
            (_position, old._position) = (old._position, _position);
            return;
        }
        Array.Copy(old._delay, _delay, _delay.Length);
        _position = old._position;
    }
}

/// <summary>Schroeder-style reverb: four damped parallel feedback combs and
/// two serial allpasses per channel. No convolution, crossfeed, or added dry latency.</summary>
internal sealed class ReverbProcessor : DelayEffectProcessor
{
    private float[][] _buffers;
    private int[] _positions = new int[6];
    private readonly float[] _feedback = new float[4];
    private float[] _lowpasses;
    private readonly float _damping;

    /// <summary>Allocate parallel comb and serial allpass delays at this sample rate.</summary>
    public ReverbProcessor(EffectSpec spec, PcmFormat format) : base(spec, format, spec.Value * 2 + 0.1)
    {
        // Fixed delay times are converted to frames; feedback reaches -60 dB over the chosen decay.
        double[] seconds = [0.0297, 0.0371, 0.0411, 0.0437, 0.005, 0.0017];
        _buffers = seconds.Select(s => new float[Math.Max(1, (int)Math.Round(s * format.SampleRate)) * format.Channels]).ToArray();

        for (var i = 0; i < 4; i++)
            _feedback[i] = (float)Math.Pow(0.001, (_buffers[i].Length / (double)format.Channels) / (format.SampleRate * spec.Value));
        
        _lowpasses = new float[4 * format.Channels];
        _damping = spec.Damping;
    }

    /// <summary>Build a damped comb response, then diffuse it through two allpasses.</summary>
    protected override float Tick(float input, int channel)
    {
        // Parallel combs build the decay; serial allpasses diffuse their combined output.
        var wet = 0f;
        for (var i = 0; i < 4; i++)
        {
            var delayed = _buffers[i][_positions[i] + channel];
            var state = i * Channels + channel;
            var filtered = delayed * (1 - _damping) + _lowpasses[state] * _damping;
            _lowpasses[state] = filtered;
            _buffers[i][_positions[i] + channel] = input + filtered * _feedback[i];
            wet += delayed * 0.25f;
        }

        for (var i = 4; i < 6; i++)
        {
            var delayed = _buffers[i][_positions[i] + channel];
            var output = delayed - 0.5f * wet;
            _buffers[i][_positions[i] + channel] = wet + 0.5f * output;
            wet = output;
        }
        return wet;
    }

    /// <summary>Advance each delay ring once after all channels have been processed.</summary>
    protected override void NextFrame()
    {
        for (var i = 0; i < _positions.Length; i++)
        {
            _positions[i] += Channels;
            if (_positions[i] == _buffers[i].Length) _positions[i] = 0;
        }
    }

    /// <summary>Clear delay and damping state before a fresh render.</summary>
    protected override void ClearBuffers()
    {
        foreach (var buffer in _buffers) Array.Clear(buffer);
        Array.Clear(_positions);
        Array.Clear(_lowpasses);
    }

    protected override void TransferBuffers(DelayEffectProcessor previous, bool exchange)
    {
        var old = (ReverbProcessor)previous;
        if (exchange)
        {
            (_buffers, old._buffers) = (old._buffers, _buffers);
            (_positions, old._positions) = (old._positions, _positions);
            (_lowpasses, old._lowpasses) = (old._lowpasses, _lowpasses);
            return;
        }
        for (var i = 0; i < _buffers.Length; i++) Array.Copy(old._buffers[i], _buffers[i], _buffers[i].Length);
        Array.Copy(old._positions, _positions, _positions.Length);
        Array.Copy(old._lowpasses, _lowpasses, _lowpasses.Length);
    }
}

/// <summary>Memoryless symmetric tanh saturation. Wet output trim does not
/// affect the dry signal. No oversampling: high drive can alias.</summary>
internal sealed class DistortionProcessor : IAudioProcessor
{
    public bool CanSkipSilence => true;

    private readonly double _drive;
    private readonly double _output;
    private readonly float _mix;

    /// <summary>Precompute drive, wet output trim, and dry/wet mix.</summary>
    public DistortionProcessor(EffectSpec spec)
    {
        _drive = Math.Pow(10, spec.Value / 20d);
        _output = Math.Pow(10, spec.OutputDb / 20d);
        _mix = spec.Mix;
    }

    /// <summary>Blend the untouched dry signal with memoryless tanh saturation.</summary>
    public void Process(Span<float> samples)
    {
        if (_mix == 0 || AudioBlock.IsSilent(samples)) return;
        for (var i = 0; i < samples.Length; i++)
            samples[i] = (float)(samples[i] * (1 - _mix) + Math.Tanh(samples[i] * _drive) * _output * _mix);
    }
    public void Reset() { }
}
