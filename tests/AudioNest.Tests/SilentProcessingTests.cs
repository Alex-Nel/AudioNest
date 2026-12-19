using System.Runtime.InteropServices;
using AudioNest.Audio;
using AudioNest.Audio.Effects;
using AudioNest.Domain;
using AudioNest.Hardware;
using Xunit;

namespace AudioNest.Tests;

public sealed class SilentProcessingTests
{
    private static void EqualBits(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual) =>
        Assert.True(MemoryMarshal.AsBytes(expected).SequenceEqual(MemoryMarshal.AsBytes(actual)));

    [Fact]
    public void SilenceRequiresExactClearedSamplesIncludingTheLastLane()
    {
        var samples = new float[521];
        Assert.True(AudioBlock.IsSilent(samples));
        foreach (var sample in new[] { -0f, float.Epsilon, -float.Epsilon, float.NaN, float.PositiveInfinity, .1f })
        foreach (var index in new[] { 0, 1, 15, 256, 519, 520 })
        {
            samples[index] = sample;
            Assert.False(AudioBlock.IsSilent(samples));
            samples[index] = 0;
        }
    }

    [Theory]
    [InlineData(8000, 1)]
    [InlineData(22050, 2)]
    [InlineData(44100, 1)]
    [InlineData(48000, 2)]
    [InlineData(192000, 2)]
    public void SilentBlocksAndHandoffsMatchUninterruptedProcessing(int rate, int channels)
    {
        var format = new PcmFormat(rate, channels);
        var random = new Random(923);
        foreach (var kind in new[] { EffectKind.Compressor, EffectKind.Limiter, EffectKind.NoiseReduction,
                     EffectKind.Echo, EffectKind.Reverb, EffectKind.Distortion })
        {
            var spec = BuiltInEffects.Create(kind) with { ReleaseMs = 37, MakeupDb = 2.1f };
            IAudioProcessor Create() => BuiltInEffectFactory.Shared.Create(spec, format);
            var processor = Create();
            var reference = Create();
            Assert.True(processor.CanSkipSilence);
            foreach (var gap in new[] { 1, 17, 256, 1023, 2081, rate / 3, rate * 4 })
            {
                const int burst = 83;
                var signal = new float[(burst * 2 + gap) * channels];
                for (var i = 0; i < burst * channels; i++)
                {
                    signal[i] = random.NextSingle() * 4 - 2;
                    signal[^(i + 1)] = random.NextSingle() * .3f - .15f;
                }

                // Both ends contain audio, forcing the original per-frame DSP
                // for the entire reference, including every frame of the gap.
                var expected = signal.ToArray();
                reference.Process(expected);
                processor.Process(signal.AsSpan(0, burst * channels));
                var at = burst;
                while (at < gap + burst)
                {
                    var count = Math.Min(gap + burst - at, 251);
                    if (!processor.CanSkipSilence) processor.Process(signal.AsSpan(at * channels, count * channels));
                    at += count;
                }
                var next = Create();
                next.CopyStateFrom(processor);
                next.Process(signal.AsSpan(at * channels));
                EqualBits(expected, signal);
                processor = next;
            }
            processor.Reset();
            Assert.True(processor.CanSkipSilence);
        }
    }

    [Theory]
    [InlineData(EffectKind.Compressor)]
    [InlineData(EffectKind.Limiter)]
    [InlineData(EffectKind.NoiseReduction)]
    [InlineData(EffectKind.Echo)]
    [InlineData(EffectKind.Reverb)]
    public void StateMustFinishEvolvingBeforeAnEntireGapCanBeSkipped(EffectKind kind)
    {
        var spec = BuiltInEffects.Create(kind) with { ReleaseMs = 10 };
        var processor = BuiltInEffectFactory.Shared.Create(spec, new(8000, 2));
        processor.Process([2, -2]);
        Assert.False(processor.CanSkipSilence);
        var block = new float[512];
        for (var i = 0; i < 400 && !processor.CanSkipSilence; i++)
        {
            Array.Clear(block);
            processor.Process(block);
        }
        Assert.True(processor.CanSkipSilence);
        Array.Clear(block);
        processor.Process(block);
        Assert.True(AudioBlock.IsSilent(block));
        processor.Process([2, -2]);
        Assert.False(processor.CanSkipSilence);
    }

    private static AudioProject SparseProject()
    {
        var project = TestProjects.Create(301);
        var row = project.Tracks[0];
        var clip = row.Clips[0];
        AudioTrack Track(int offset, params EffectSpec[] chain) => row with
        {
            Id = Guid.NewGuid(), Effects = [.. chain],
            Clips = [clip with { Id = Guid.NewGuid(), Start = 4201 + offset },
                clip with { Id = Guid.NewGuid(), Start = 48200 + offset }]
        };
        return project with
        {
            SampleRate = 8000,
            Tracks =
            [
                Track(0, new(EffectKind.Echo, 80, Feedback: .5f), BuiltInEffects.Create(EffectKind.NoiseReduction)),
                Track(61, BuiltInEffects.Create(EffectKind.Compressor), new(EffectKind.Reverb, .3f),
                    BuiltInEffects.Create(EffectKind.Limiter)),
                Track(173, new(EffectKind.Gain, 1.4f), new(EffectKind.HardLimiter, .8f),
                    BuiltInEffects.Create(EffectKind.Distortion), new(EffectKind.Amplifier, -4))
            ]
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlaybackAndParallelExportPreserveDelayedOutputAndResumeAfterGaps(bool parallelClips)
    {
        var project = SparseProject();
        if (parallelClips)
        {
            // Force the other export strategy: overlapping heavy clips on
            // one track, with a delay that must continue into the gap.
            var track = project.Tracks[0];
            var first = track.Clips[0] with { Effects = [BuiltInEffects.Create(EffectKind.Distortion)] };
            var overlap = first with { Id = Guid.NewGuid(), Start = first.Start + 103 };
            project = project with { Tracks = [track with { Clips = [first, overlap, track.Clips[1]] }] };
        }

        var input = Enumerable.Range(0, 602).Select(i => .9f * MathF.Cos(i * .123f)).ToArray();
        using var source = new AudioBuffer(new DecodedAudio(new(8000, 2), input));
        var expected = new float[project.Duration * 2];
        foreach (var track in project.Tracks)
        {
            var samples = new float[expected.Length];
            foreach (var clip in track.Clips)
            {
                var burst = input.ToArray();
                foreach (var effect in clip.Effects)
                    BuiltInEffectFactory.Shared.Create(effect, source.Format).Process(burst);
                AudioMixer.Add(burst, samples.AsSpan((int)clip.Start * 2), 1, 1);
            }
            foreach (var effect in track.Effects)
                BuiltInEffectFactory.Shared.Create(effect, source.Format).Process(samples);
            AudioMixer.Add(samples, expected, 1, 1);
        }
        AudioBlock.Clip(expected, 1);
        Assert.False(AudioBlock.IsSilent(expected.AsSpan(4900 * 2, 1000)));
        Assert.True(AudioBlock.IsSilent(expected.AsSpan(30000 * 2, 4000)));

        using var plan = new RenderPlan(project, _ => source);
        var actual = new float[expected.Length];
        for (var at = 0; at < actual.Length; at += 514)
            Assert.True(plan.TryRender(at / 2, actual.AsSpan(at, Math.Min(514, actual.Length - at))));
        EqualBits(expected, actual);

        if (OfflineWork.Width > 1) Assert.NotNull(plan.CreateExportMixer());
        var offset = 0;
        AudioExporter.RenderBlocks(plan, default, block =>
        {
            EqualBits(expected.AsSpan(offset, block.Length), block);
            offset += block.Length;
        }, null);
        Assert.Equal(expected.Length, offset);
    }

    private sealed class GeneratorFactory : IAudioEffectFactory
    {
        public IAudioProcessor Create(EffectSpec description, PcmFormat format) => new Generator();

        private sealed class Generator : IAudioProcessor
        {
            public void Process(Span<float> samples) => samples.Fill(.25f);
            public void Reset() { }
        }
    }

    [Fact]
    public void UnknownProcessorsStillReceiveSilentInputEvenWithoutATail()
    {
        var project = TestProjects.Create(1, 4096);
        project = project with { Tracks = [project.Tracks[0] with { Effects = [new(EffectKind.Gain, 1)] }] };
        using var source = TestProjects.Buffer(1);
        using var plan = new RenderPlan(project, _ => source, new GeneratorFactory());
        var output = new float[512];
        Assert.True(plan.TryRender(0, output));
        Assert.All(output, x => Assert.Equal(.25f, x));
    }

    [Fact]
    [Trait("Category", "AudioAllocation")]
    public void GapsTailsAndResumptionAllocateNothingInTheCallback()
    {
        using var source = TestProjects.Buffer(301, 1.2f, 8000);
        using var plan = new RenderPlan(SparseProject(), _ => source);
        var block = new float[512];
        void Run()
        {
            for (var at = 0; at < plan.Duration; at += 256)
                plan.TryRender(at, block);
        }
        Run();
        plan.Reset();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run();
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }
}
