using System.Runtime.InteropServices;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Audio.Effects;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Plugins;
using Xunit;

namespace AudioNest.Tests;

public sealed partial class PluginTests
{
    private sealed class ObservedWaveform(IExactWaveform inner) : IExactWaveform
    {
        public IAudioSource Source => inner.Source;
        public int Calls;

        public WavePeak Peak(long from, long to, bool mono = false) =>
            throw new InvalidOperationException("A display preview cannot drive normalization.");

        public WavePeak MeasureExact(long from, long to, bool mono, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return inner.MeasureExact(from, to, mono, token);
        }
    }

    private sealed class CustomEffects : IAudioEffectFactory
    {
        public IAudioProcessor Create(EffectSpec description, PcmFormat format) =>
            BuiltInEffectFactory.Shared.Create(description, format);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedClipPeaksMatchPcmAcrossTrimsLayoutsAndGains(bool disk)
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, disk ? 0 : 16 << 20);
        const int frames = 256 * 1024 + 83;
        var random = new Random(9124);
        var samples = new float[frames * 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = random.NextSingle() - .5f;
        // Excluded peaks in the same overview bins must never leak across a trim.
        samples[2] = 3;
        samples[^3] = -4;
        using var spool = storage.Create(new(48000, 2), frames);
        spool.Append(samples);
        using var source = spool.Complete();
        Assert.Equal(disk, source.IsDiskBacked);
        var waveform = new ObservedWaveform(Assert.IsAssignableFrom<IExactWaveform>(source.Waveform));
        using var observed = new AudioBuffer(source.Source, waveform);
        var project = TestProjects.Create(frames);
        var row = project.Tracks[0];
        var normalize = new EffectSpec(EffectKind.Normalizer, .71f);
        var package = EffectPackages.Apply(new(Guid.NewGuid(), "Normalize", "",
            [new(EffectKind.Gain, 2, Bypassed: true), normalize]));
        var scratch = new float[samples.Length];

        foreach (var mono in new[] { false, true })
        for (var i = 0; i < 48; i++)
        {
            var (start, end) = i switch
            {
                0 => (0, frames), 1 => (2, frames - 2), 2 => (4096, frames), 3 => (255, 257),
                4 => (4095, 4096), 5 => (256, 8192), 6 => (frames - 83, frames),
                _ => (random.Next(0, frames / 2), random.Next(frames / 2, frames))
            };
            var clip = row.Clips[0] with
            {
                SourceOffset = start, Length = end - start, Start = 17, Pan = -.6f,
                Volume = i switch { 3 => 0, 4 => 2, _ => random.NextSingle() * 2 }, Effects = [package]
            };
            var next = project with { Tracks = [row with
            {
                Layout = mono ? TrackChannelLayout.Mono : TrackChannelLayout.Stereo, Clips = [clip]
            }] };
            var raw = scratch.AsSpan(0, (end - start) * 2);
            samples.AsSpan(start * 2, raw.Length).CopyTo(raw);
            AudioBlock.ApplyClipInput(raw, mono, clip.Volume);
            using var plan = new RenderPlan(next, _ => observed);
            Assert.Equal(AudioBlock.Peak(raw, 0), plan.Analyses[(clip.Id, false, 0)].Peak);
        }
        Assert.Equal(96, waveform.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyLeadingClipNormalizerUsesWaveformAcrossLiveAndBakedChains(bool disk)
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, disk ? 0 : 16 << 20);
        const int frames = 18037;
        using var source = SignalBuffer(frames);
        var waveform = new ObservedWaveform(Assert.IsAssignableFrom<IExactWaveform>(source.Waveform));
        using var observed = new AudioBuffer(source.Source, waveform);
        using var uncached = new AudioBuffer(source.Source, AudioStorage.NoWaveform.Instance);
        var project = TestProjects.Create(frames);
        var row = project.Tracks[0];
        project = project with { Tracks = [row with
        {
            Layout = TrackChannelLayout.Mono,
            Clips = [row.Clips[0] with { SourceOffset = 73, Length = frames - 117, Volume = .73f }]
        }] };
        var normal = new EffectSpec(EffectKind.Normalizer, .67f);
        var gain = new EffectSpec(EffectKind.Gain, .42f);

        void Check(bool track, int lookups, params EffectSpec[] effects)
        {
            var next = Chain(project, track, effects);
            var before = waveform.Calls;
            using var root = new PluginRenderCache(new GainRenderer());
            using var actual = root.Fork(storage);
            using var reference = root.Fork(storage);
            using var fast = actual.Prepare(next, _ => observed);
            using var slow = reference.Prepare(next, _ => uncached);
            var a = Render(fast, (int)next.Duration);
            var b = Render(slow, (int)next.Duration);
            Assert.True(MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(b.AsSpan())));
            Assert.Equal(lookups, waveform.Calls - before);
        }

        Check(false, 1, normal, gain, normal);
        Check(false, 1, normal, Plugin(.7f), normal);
        Check(false, 1, normal, BuiltInEffects.Create(EffectKind.RNNoise));
        Check(false, 0, Plugin(.7f), normal);
        Check(false, 0, gain, normal);
        Check(true, 0, normal);
        Check(true, 0, normal, Plugin(.7f));
    }

    [Fact]
    public void SharedDiskWaveformSupportsParallelTrimsAndSelectiveReanalysis()
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, 0);
        const int frames = 300017;
        using var spool = storage.Create(new(48000, 2), frames);
        var samples = new float[frames * 2];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = MathF.Sin(i * .07f) * (i / (float)samples.Length);
        spool.Append(samples);
        using var source = spool.Complete();
        var waveform = new ObservedWaveform(Assert.IsAssignableFrom<IExactWaveform>(source.Waveform));
        using var observed = new AudioBuffer(source.Source, waveform);
        using var uncached = new AudioBuffer(source.Source, AudioStorage.NoWaveform.Instance);
        var project = TestProjects.Create(frames);
        var row = project.Tracks[0];
        var clip = row.Clips[0];
        project = project with { Tracks = [row with
        {
            Clips = [.. Enumerable.Range(0, 12).Select(i => clip with
            {
                Id = Guid.NewGuid(), SourceOffset = i * 4097L, Length = 70001 + i * 503, Start = i * 80000L,
                Effects = [new(EffectKind.Normalizer, .57f)]
            })]
        }] };
        using var first = new RenderPlan(project, _ => observed);
        Assert.Equal(12, waveform.Calls);

        var clips = project.Tracks[0].Clips;
        var edited = ProjectEdits.UpdateClip(project, clips[0].Id, c => c with { Volume = .17f });
        edited = ProjectEdits.UpdateClip(edited, clips[1].Id, c => c with { SourceOffset = 251 });
        edited = ProjectEdits.UpdateClip(edited, clips[2].Id, c => c with { Pan = .75f });
        using var next = new RenderPlan(edited, _ => observed, previous: first);
        using var reference = new RenderPlan(edited, _ => uncached);
        Assert.Equal(14, waveform.Calls);
        Assert.Equal(2, next.NormalizationAnalysisCount);
        foreach (var (key, analysis) in reference.Analyses)
            Assert.Equal(analysis.Peak, next.Analyses[key].Peak);
    }

    [Fact]
    public void UnrelatedWaveformsAndCustomFactoriesKeepThePcmPath()
    {
        using var source = TestProjects.Buffer(1000, .25f);
        using var other = TestProjects.Buffer(1000, .75f);
        var waveform = new ObservedWaveform(Assert.IsAssignableFrom<IExactWaveform>(source.Waveform));
        using var mismatch = new AudioBuffer(other.Source, waveform);
        using var wrapper = new AudioBuffer(new SerialSource(source.Source), waveform);
        using var observed = new AudioBuffer(source.Source, waveform);
        var project = Chain(TestProjects.Create(1000), false, new EffectSpec(EffectKind.Normalizer, .6f));
        using var a = new RenderPlan(project, _ => mismatch);
        using var b = new RenderPlan(project, _ => wrapper);
        using var c = new RenderPlan(project, _ => observed, new CustomEffects());
        foreach (var plan in new[] { a, b, c }) Assert.Equal(.6f, Render(plan, 1)[0]);
        Assert.Equal(0, waveform.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExactPeakPreservesSilenceSubnormalGainOverflowAndCancellation(bool disk)
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, disk ? 0 : 16 << 20);
        var data = new float[2048];
        data[0] = 3 * float.Epsilon;
        data[1] = -float.Epsilon;
        data[^1] = -float.MaxValue;
        using var spool = storage.Create(new(48000, 2), 1024);
        spool.Append(data);
        using var buffer = spool.Complete();
        var clip = TestProjects.Create(1024).Tracks[0].Clips[0] with { Volume = .5f, Length = 256 };
        Assert.Equal(2d * float.Epsilon, NormalizationAnalyzer.ClipInputPeak(buffer, clip, false, default));
        Assert.Equal((double)float.Epsilon, NormalizationAnalyzer.ClipInputPeak(buffer, clip, true, default));
        Assert.Equal(0d, NormalizationAnalyzer.ClipInputPeak(buffer, clip with { SourceOffset = 256 }, false, default));
        Assert.Throws<InvalidDataException>(() => NormalizationAnalyzer.ClipInputPeak(buffer,
            clip with { Length = 1024, Volume = 2 }, false, default));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            NormalizationAnalyzer.ClipInputPeak(buffer, clip, false, new CancellationToken(true)));
    }
}
