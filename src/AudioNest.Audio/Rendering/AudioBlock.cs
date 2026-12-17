using System.Numerics;
using System.Runtime.InteropServices;

namespace AudioNest.Audio;

/// <summary>Shared PCM operations for the mixer, normalization and offline effect adapters.</summary>
public static class AudioBlock
{
    public const int Frames = 1024;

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

    public static double Peak(ReadOnlySpan<float> samples, double peak)
    {
        foreach (var sample in samples)
        {
            if (!float.IsFinite(sample)) throw new InvalidDataException("Effects produced non-finite audio. Reduce gain before normalizing.");
            peak = Math.Max(peak, Math.Abs((double)sample));
        }
        return peak;
    }
}
