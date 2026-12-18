using System.Numerics;
using System.Runtime.InteropServices;
using AudioNest.Audio;
using AudioNest.Audio.Effects;
using AudioNest.Domain;
using Xunit;

namespace AudioNest.Tests;

public sealed class VectorProcessingTests
{
    private static void EqualBits(float[] expected, float[] actual) =>
        Assert.True(MemoryMarshal.AsBytes(expected.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.AsSpan())));

    [Fact]
    public void BuiltInLevelsMatchScalarRoundingAtEveryBlockRemainder()
    {
        var random = new Random(321);
        for (var length = 0; length <= Vector<float>.Count * 3 + 1; length++)
        {
            var data = Enumerable.Range(0, length).Select(i => i switch
            {
                0 => -0f, 1 => float.Epsilon, 2 => -float.Epsilon, 3 => float.MaxValue,
                _ => random.NextSingle() * 4 - 2
            }).ToArray();
            void Check(EffectKind kind, float value, Func<float, float> scalar)
            {
                var samples = data.ToArray();
                var processor = BuiltInEffectFactory.Shared.Create(new(kind, value), new(48000, 1));
                if (processor is IPeakNormalizer normalizer) normalizer.SetInputPeak(.7123456789);
                processor.Process(samples);
                EqualBits(data.Select(scalar).ToArray(), samples);
            }

            Check(EffectKind.Gain, .81f, x => x * .81f);
            Check(EffectKind.Amplifier, -7f, x => x * (float)Math.Pow(10, -7d / 20));
            Check(EffectKind.Normalizer, .93f, x => (float)(x * (.93f / .7123456789)));
            Check(EffectKind.HardLimiter, .72f, x => Math.Clamp(x, -.72f, .72f));
            Assert.Equal(data.Aggregate(.78123456789, (peak, x) => Math.Max(peak, Math.Abs((double)x))),
                AudioBlock.Peak(data, .78123456789));
        }
    }

    [Fact]
    public void NormalizerRetainsDoubleGainForSubnormalSignals()
    {
        var samples = Enumerable.Repeat(float.Epsilon, 257).ToArray();
        var normalizer = new PeakNormalizerProcessor(.875f);
        normalizer.SetInputPeak(float.Epsilon);
        normalizer.Process(samples);
        Assert.All(samples, sample => Assert.Equal(.875f, sample));
    }

    [Fact]
    public void InvalidAudioIsRejectedInEveryLaneAndTheTail()
    {
        var samples = new float[Vector<float>.Count * 2 + 3];
        foreach (var invalid in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = invalid;
            Assert.False(AudioBlock.WithinCeiling(samples, float.MaxValue));
            Assert.Throws<InvalidDataException>(() => AudioBlock.Peak(samples, 0));
            AudioBlock.Clip(samples, 1);
            if (float.IsNaN(invalid)) Assert.True(float.IsNaN(samples[i]));
            else Assert.Equal(MathF.CopySign(1, invalid), samples[i]);
            samples[i] = 0;
        }
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(22050)]
    [InlineData(48000)]
    [InlineData(192000)]
    public void StereoBandsMatchScalarThroughSilenceAndStateTransfers(int rate)
    {
        var spec = BuiltInEffects.Create(EffectKind.NoiseReduction) with { Value = -28 };
        var scalar = new NoiseReductionProcessor(spec, new(rate, 2));
        var stereo = new NoiseReductionProcessor(spec, new(rate, 2));
        var random = new Random(719);
        foreach (var frames in new[] { 1, 21, 1024, 83, 4001 })
        {
            var expected = Enumerable.Range(0, frames * 2)
                .Select(i => i % 57 < 10 ? 0 : random.NextSingle() * .19f - .095f).ToArray();
            var actual = expected.ToArray();
            scalar.ProcessScalar(expected);
            stereo.Process(actual);
            EqualBits(expected, actual);
            scalar.AdvanceSilence(37);
            stereo.AdvanceSilence(37);
            var next = new NoiseReductionProcessor(spec, new(rate, 2));
            next.CopyStateFrom(stereo);
            stereo = next;
        }
    }
}
