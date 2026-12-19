using System.Numerics;
using System.Runtime.InteropServices;

namespace AudioNest.Audio;

// The disk cache stores these four floats in order: stereo min/max, mono min/max.
internal readonly record struct WaveformBin(WavePeak Stereo, WavePeak Mono)
{
    internal const int Frames = 256;
    private const string InvalidSamples = "Audio contains non-finite samples.";

    private static WavePeak Merge(WavePeak a, WavePeak b) =>
        new(Math.Min(a.Minimum, b.Minimum), Math.Max(a.Maximum, b.Maximum));

    internal WaveformBin Add(WaveformBin other) => new(Merge(Stereo, other.Stereo), Merge(Mono, other.Mono));

    // Zoomed-in columns need only the requested envelope. For an unfolded
    // peak the interleaved samples can be scanned as one flat sequence.
    internal static WavePeak Measure(ReadOnlySpan<float> samples, int channels, bool mono)
    {
        var fold = mono && channels == 2;
        if (!UseSimd(samples.Length)) return MeasureScalar(samples, fold);
        return fold ? Scan(samples, 2).Mono : Scan(samples, 1).Stereo;
    }

    // At high zoom the cost of reducing the lanes outweighs the scan.
    private static bool UseSimd(int count) => Vector.IsHardwareAccelerated && count >= 4 * Vector<float>.Count;

    // Input always starts on a frame boundary. Every SIMD width contains whole
    // stereo pairs, leaving only complete frames for the scalar remainder.
    internal static WaveformBin Scan(ReadOnlySpan<float> samples, int channels)
    {
        if (!UseSimd(samples.Length)) return ScanScalar(samples, channels);

        var vectors = MemoryMarshal.Cast<float, Vector<float>>(samples);
        var min = Vector<float>.Zero;
        var max = Vector<float>.Zero;
        var low = Vector<float>.Zero;
        var high = Vector<float>.Zero;
        foreach (var input in vectors)
        {
            if (!Vector.LessThanOrEqualAll(Vector.Abs(input), new Vector<float>(float.MaxValue)))
                throw new InvalidDataException(InvalidSamples);

            // Min must preserve -0. Max can use the native instruction because
            // all samples are finite and Reduce includes +0 in the maximum.
            min = Vector.Min(min, input);
            max = Vector.MaxNative(max, input);
            if (channels == 1) continue;

            // Swap adjacent floats within each 64-bit stereo frame. Halve
            // before adding, matching the mixer's rounding and overflow rules.
            var halves = input * .5f;
            var pairs = Vector.AsVectorUInt64(halves);
            var mono = halves + Vector.AsVectorSingle((pairs << 32) | (pairs >> 32));
            low = Vector.Min(low, mono);
            high = Vector.MaxNative(high, mono);
        }

        var stereo = Reduce(min, max);
        var bin = new WaveformBin(stereo, channels == 1 ? stereo : Reduce(low, high));
        var tail = samples[(vectors.Length * Vector<float>.Count)..];
        return tail.IsEmpty ? bin : bin.Add(ScanScalar(tail, channels));
    }

    private static WavePeak Reduce(Vector<float> min, Vector<float> max)
    {
        float low = 0, high = 0;
        for (var i = 0; i < Vector<float>.Count; i++)
        {
            low = Math.Min(low, min[i]);
            high = Math.Max(high, max[i]);
        }
        return new(low, high);
    }

    private static WavePeak MeasureScalar(ReadOnlySpan<float> samples, bool fold)
    {
        float min = 0, max = 0;
        for (var i = 0; i < samples.Length; i += fold ? 2 : 1)
        {
            var sample = fold ? samples[i] * .5f + samples[i + 1] * .5f : samples[i];
            if (!float.IsFinite(sample)) throw new InvalidDataException(InvalidSamples);
            min = Math.Min(min, sample);
            max = Math.Max(max, sample);
        }
        return new(min, max);
    }

    private static WaveformBin ScanScalar(ReadOnlySpan<float> samples, int channels)
    {
        if (channels == 1)
        {
            var peak = MeasureScalar(samples, false);
            return new(peak, peak);
        }

        float min = 0, max = 0, low = 0, high = 0;
        for (var i = 0; i < samples.Length; i += 2)
        {
            var left = samples[i];
            var right = samples[i + 1];
            if (!float.IsFinite(left) || !float.IsFinite(right))
                throw new InvalidDataException(InvalidSamples);
            var mono = left * .5f + right * .5f;
            min = Math.Min(min, Math.Min(left, right));
            max = Math.Max(max, Math.Max(left, right));
            low = Math.Min(low, mono);
            high = Math.Max(high, mono);
        }
        return new(new(min, max), new(low, high));
    }
}
