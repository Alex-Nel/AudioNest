using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AudioNest.Audio;

/// <summary>Shared PCM operations for the mixer, normalization and offline effect adapters.</summary>
public static class AudioBlock
{
    public const int Frames = 1024;

    // Only accept the bits produced by a cleared buffer. Negative zero,
    // subnormals and non-finite samples retain the ordinary processing path.
    internal static bool IsSilent(ReadOnlySpan<float> samples) =>
        !MemoryMarshal.Cast<float, int>(samples).ContainsAnyExcept(0);

    // Repeat the processor's original rounding at each frame. Once the next
    // value is identical, every remaining step has exactly the same inputs.
    // This also stops repeated arithmetic on stationary subnormal values.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool AdvanceEnvelope(ref double state, double target, double coefficient, int frames)
    {
        var value = state;
        for (var i = 0; i < frames; i++)
        {
            var next = target + coefficient * (value - target);
            if (next == value)
            {
                state = next;
                return true;
            }
            value = next;
        }
        state = value;
        return false;
    }

    public static void ApplyClipInput(Span<float> stereo, bool mono, float volume)
    {
        if (mono) FoldMono(stereo);
        Scale(stereo, volume);
    }

    internal static void FoldMono(Span<float> samples)
    {
        for (var i = 0; i < samples.Length; i += 2)
            samples[i] = samples[i + 1] = samples[i] * 0.5f + samples[i + 1] * 0.5f;
    }

    internal static void Scale(Span<float> samples, float gain)
    {
        if (gain == 1) return;
        if (Vector.IsHardwareAccelerated)
        {
            var vectors = MemoryMarshal.Cast<float, Vector<float>>(samples);
            foreach (ref var vector in vectors) vector *= gain;
            samples = samples[(vectors.Length * Vector<float>.Count)..];
        }
        foreach (ref var sample in samples) sample *= gain;
    }

    // Normalization can require a gain outside the float range. Widen before
    // multiplying so each sample rounds only once, exactly as in scalar DSP.
    internal static void Normalize(Span<float> samples, double gain)
    {
        if (gain == 1) return;
        if (Vector.IsHardwareAccelerated)
        {
            var vectors = MemoryMarshal.Cast<float, Vector<float>>(samples);
            foreach (ref var vector in vectors)
            {
                Vector.Widen(vector, out var low, out var high);
                vector = Vector.Narrow(low * gain, high * gain);
            }
            samples = samples[(vectors.Length * Vector<float>.Count)..];
        }
        foreach (ref var sample in samples) sample = (float)(sample * gain);
    }

    internal static void Clip(Span<float> samples, float ceiling)
    {
        if (Vector.IsHardwareAccelerated)
        {
            var vectors = MemoryMarshal.Cast<float, Vector<float>>(samples);
            var high = new Vector<float>(ceiling);
            var low = -high;
            foreach (ref var vector in vectors)
            {
                // Ordered comparisons leave NaNs and signed zero untouched.
                vector = Vector.ConditionalSelect(Vector.LessThan(vector, low), low, vector);
                vector = Vector.ConditionalSelect(Vector.GreaterThan(vector, high), high, vector);
            }
            samples = samples[(vectors.Length * Vector<float>.Count)..];
        }
        foreach (ref var sample in samples) sample = Math.Clamp(sample, -ceiling, ceiling);
    }

    // Ordered comparisons reject NaN as well as infinities, including in
    // the scalar remainder of a partial block.
    internal static bool WithinCeiling(ReadOnlySpan<float> samples, float ceiling)
    {
        if (Vector.IsHardwareAccelerated)
        {
            var vectors = MemoryMarshal.Cast<float, Vector<float>>(samples);
            var limit = new Vector<float>(ceiling);
            foreach (var vector in vectors)
                if (!Vector.LessThanOrEqualAll(Vector.Abs(vector), limit)) return false;
            samples = samples[(vectors.Length * Vector<float>.Count)..];
        }
        foreach (var sample in samples)
            if (!(Math.Abs(sample) <= ceiling)) return false;
        return true;
    }

    public static double Peak(ReadOnlySpan<float> samples, double peak)
    {
        const string error = "Effects produced non-finite audio. Reduce gain before normalizing.";
        if (Vector.IsHardwareAccelerated && samples.Length >= Vector<float>.Count)
        {
            var vectors = MemoryMarshal.Cast<float, Vector<float>>(samples);
            var maxima = Vector<float>.Zero;
            foreach (var vector in vectors)
            {
                var magnitude = Vector.Abs(vector);
                if (!Vector.LessThanOrEqualAll(magnitude, new Vector<float>(float.MaxValue)))
                    throw new InvalidDataException(error);
                maxima = Vector.Max(maxima, magnitude);
            }
            for (var i = 0; i < Vector<float>.Count; i++) peak = Math.Max(peak, maxima[i]);
            samples = samples[(vectors.Length * Vector<float>.Count)..];
        }
        foreach (var sample in samples)
        {
            if (!float.IsFinite(sample)) throw new InvalidDataException(error);
            peak = Math.Max(peak, Math.Abs((double)sample));
        }
        return peak;
    }
}
