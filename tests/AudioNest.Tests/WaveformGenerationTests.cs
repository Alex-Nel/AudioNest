using System.Runtime.InteropServices;
using AudioNest.Audio;
using AudioNest.Hardware;
using Xunit;

namespace AudioNest.Tests;

public sealed class WaveformGenerationTests
{
    // Independent scalar reference: keep zero in both envelopes and fold
    // each stereo frame before taking extrema, including at partial edges.
    private static WavePeak Reference(ReadOnlySpan<float> samples, int channels, bool mono)
    {
        var fold = mono && channels == 2;
        float min = 0, max = 0;
        for (var i = 0; i < samples.Length; i += fold ? 2 : 1)
        {
            var value = fold ? samples[i] * .5f + samples[i + 1] * .5f : samples[i];
            min = Math.Min(min, value);
            max = Math.Max(max, value);
        }
        return new(min, max);
    }

    private static void EqualBits(WavePeak expected, WavePeak actual)
    {
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.Minimum), BitConverter.SingleToInt32Bits(actual.Minimum));
        Assert.Equal(BitConverter.SingleToInt32Bits(expected.Maximum), BitConverter.SingleToInt32Bits(actual.Maximum));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void UnalignedRangesAndEveryRemainderMatchScalarPeaks(int channels)
    {
        var random = new Random(135);
        var samples = Enumerable.Range(0, 514 * channels).Select(_ => random.NextSingle() * 4 - 2).ToArray();
        for (var length = 0; length <= 513; length++)
        {
            var span = samples.AsSpan(channels, length * channels);
            var bin = WaveformBin.Scan(span, channels);
            EqualBits(Reference(span, channels, false), bin.Stereo);
            EqualBits(Reference(span, channels, true), bin.Mono);
            EqualBits(bin.Stereo, WaveformBin.Measure(span, channels, false));
            EqualBits(bin.Mono, WaveformBin.Measure(span, channels, true));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ExtremaPreserveSignedZeroPhaseCancellationAndSubnormalRounding(int channels)
    {
        var samples = new float[257 * channels];
        foreach (var (left, right) in new[]
        {
            (-0f, -0f), (float.MaxValue, float.MaxValue), (-float.MaxValue, float.MaxValue),
            (float.Epsilon, float.Epsilon), (-float.Epsilon, -float.Epsilon),
            (3 * float.Epsilon, -float.Epsilon), (1f, -1f), (-.75f, .125f)
        })
        {
            for (var i = 0; i < 257; i++)
            {
                samples[i * channels] = left;
                if (channels == 2) samples[i * channels + 1] = right;
                var bin = WaveformBin.Scan(samples, channels);
                EqualBits(Reference(samples, channels, false), bin.Stereo);
                EqualBits(Reference(samples, channels, true), bin.Mono);
                samples.AsSpan(i * channels, channels).Clear();
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void NonFiniteSamplesFailInVectorLanesAndScalarRemainders(int channels)
    {
        var samples = new float[67 * channels];
        foreach (var invalid in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = invalid;
            Assert.Throws<InvalidDataException>(() => WaveformBin.Scan(samples, channels));
            Assert.Throws<InvalidDataException>(() => WaveformBin.Measure(samples, channels, true));
            samples[i] = 0;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void RamAndPersistedWaveformLevelsMatchScalarPcm(int channels)
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, 0);
        var format = new PcmFormat(48000, channels);
        const int frames = 256 * 1024 + 37;
        var random = new Random(420);
        var samples = Enumerable.Range(0, frames * channels).Select(_ => random.NextSingle() * 2 - 1).ToArray();
        var original = samples.ToArray();
        using var ram = new AudioBuffer(new DecodedAudio(format, samples));
        using var spool = storage.Create(format, frames);
        spool.Append(samples);
        using var disk = spool.Complete();
        var pcm = Assert.IsType<DiskPcm>(disk.Source);
        var waveform = Assert.IsType<DiskWaveform>(disk.Waveform);
        var offset = pcm.DataEnd;

        // Verify both serialized levels independently of the production reader.
        // Only 37 frames are valid in the final bin of each level.
        foreach (var width in new[] { 256, 4096 })
        {
            var persisted = new float[4 * ((frames + width - 1) / width)];
            var bytes = MemoryMarshal.AsBytes(persisted.AsSpan());
            DiskPcm.ReadExactly(pcm.File, offset, bytes);
            offset += bytes.Length;
            for (var start = 0; start < frames; start += width)
            {
                var end = Math.Min(start + width, frames);
                foreach (var mono in new[] { false, true })
                {
                    var expected = Reference(original.AsSpan(start * channels, (end - start) * channels), channels, mono);
                    var i = start / width * 4 + (mono ? 2 : 0);
                    EqualBits(expected, new(persisted[i], persisted[i + 1]));
                    EqualBits(expected, ram.Peak(start, end, mono));
                    if (width == 4096) EqualBits(expected, waveform.Peak(start, end, mono));
                }
            }
        }
        Assert.Equal(RandomAccess.GetLength(pcm.File), offset);
        var window = new WaveformReadWindow();
        foreach (var mono in new[] { false, true })
        {
            var page = waveform.MeasurePage(frames - 37, frames, mono, window);
            for (var i = 0; i < page.Length; i++)
            {
                var frame = frames - 37 + i;
                var expected = Reference(original.AsSpan(frame * channels, channels), channels, mono);
                EqualBits(expected, page[i]);
                EqualBits(expected, ram.Peak(frame, frame + 1, mono));
            }
        }
        Assert.True(original.AsSpan().SequenceEqual(samples));
    }
}
