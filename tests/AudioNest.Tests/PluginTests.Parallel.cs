using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Plugins;
using Xunit;

namespace AudioNest.Tests;

public sealed partial class PluginTests
{
    [Fact]
    [Trait("Category", "AudioAllocation")]
    public void RamBakeAllocatesOnlyOneFullSizePcmArray()
    {
        const int frames = 48000 * 5;
        var project = Chain(TestProjects.Create(frames), false, Plugin(1),
            new(EffectKind.Gain, .65f), new(EffectKind.Normalizer, .9f));
        using var source = SignalBuffer(frames);
        using var root = new PluginRenderCache(new GainRenderer());
        var storage = new AudioStorage();
        void Bake()
        {
            using var cache = root.Fork(storage, AudioPreparation.Transient);
            using var plan = cache.Prepare(project, _ => source);
        }

        Bake();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Bake();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var pcm = frames * ProjectPcm.BytesPerFrame;
        Assert.InRange(allocated, pcm, pcm + 128 * 1024);
        Assert.Equal(0, storage.ResidentBytes);
    }

    // Unknown readers must remain serial. Wrap the same PCM to exercise that
    // fallback as a reference without a production setting for worker count.
    private sealed class SerialSource(IAudioSource source) : IAudioSource
    {
        public PcmFormat Format => source.Format;
        public long FrameCount => source.FrameCount;
        public IRealtimeAudioReader Realtime => source.Realtime;
        public IOfflineAudioReader Offline => source.Offline;
    }

    private static AudioProject Workload(int frames, int tracks, int clips, EffectKind kind)
    {
        var effect = BuiltInEffects.Create(kind);
        return TestProjects.Create(frames) with
        {
            Tracks = [.. Enumerable.Range(0, tracks).Select(t => new AudioTrack
            {
                Layout = t % 2 == 0 ? TrackChannelLayout.Stereo : TrackChannelLayout.Mono,
                Volume = .72f, Pan = t * .1f,
                Effects = [effect, new EffectSpec(EffectKind.Gain, .83f)],
                Clips = [.. Enumerable.Range(0, clips).Select(c => new AudioClip
                {
                    AssetId = TestProjects.AssetId, Start = (clips - c) * 129 + t,
                    SourceOffset = c * 17, Length = frames - c * 59,
                    Volume = .48f, Pan = -.12f * c,
                    Effects = [effect, new EffectSpec(EffectKind.Gain, .88f)]
                })]
            })]
        };
    }

    private static AudioBuffer SignalBuffer(int frames) => new(new DecodedAudio(new(48000, 2),
        Enumerable.Range(0, frames * 2).Select(i => .21f * MathF.Sin(.042f * i)).ToArray()));

    [Theory]
    [InlineData(0)]
    [InlineData(16 << 20)]
    public void ParallelClipThenTrackBakesMatchSerialAndReleaseAllStorage(int limit)
    {
        using var directory = new TempDirectory();
        var storage = new AudioStorage(directory.Path, assetLimit: limit);
        using var root = new PluginRenderCache(new GainRenderer());
        const int frames = 12017;
        var project = Workload(frames, 3, 2, EffectKind.RNNoise);
        // Leave a raw input on every track so the serial reference also
        // takes the custom-reader fallback when mixing the baked clips.
        project = project with { Tracks = [.. project.Tracks.Select(t => t with
        {
            Clips = t.Clips.Add(new AudioClip { AssetId = TestProjects.AssetId, Length = frames })
        })] };
        using var buffer = SignalBuffer(frames);
        using var serial = new AudioBuffer(new SerialSource(buffer.Source), buffer.Waveform);
        var expected = new float[project.Duration * 2];
        var actual = new float[expected.Length];
        using (var reference = root.Fork(storage))
        using (var plan = reference.Prepare(project, _ => serial))
            plan.Render(0, expected);
        using (var cache = root.Fork(storage))
        {
            using var plan = cache.Prepare(project, _ => buffer);
            plan.Render(0, actual);
            Assert.True(expected.AsSpan().SequenceEqual(actual));
            using var repeat = cache.Prepare(project, _ => buffer);
            Assert.Equal(18, storage.Bakes);
            Assert.Equal(9, storage.Reuses);
        }
        Assert.Equal(0, storage.LiveBuffers);
        Assert.Equal(0, storage.ResidentBytes);
        Assert.Empty(Directory.EnumerateFiles(directory.Path));
    }

    [Theory]
    [InlineData(1, 6)]
    [InlineData(5, 2)]
    public void ExportPreservesSerialSamplesAndProcessorHistory(int tracks, int clips)
    {
        const int frames = 24127;
        var project = Workload(frames, tracks, clips, EffectKind.NoiseReduction);
        using var buffer = SignalBuffer(frames);
        using var plan = new RenderPlan(project, _ => buffer);
        if (OfflineWork.Width > 1) Assert.NotNull(plan.CreateExportMixer());
        var expected = new float[project.Duration * 2];
        plan.Render(0, expected);
        var offset = 0;
        AudioExporter.RenderBlocks(plan, default, block =>
        {
            Assert.True(block.SequenceEqual(expected.AsSpan(offset, block.Length)));
            offset += block.Length;
        }, null);
        Assert.Equal(expected.Length, offset);
    }

    [Fact]
    public void ExportAcrossSparseClipBoundariesMatchesSerialSamples()
    {
        const int frames = 20011;
        using var source = SignalBuffer(frames);
        var project = Workload(frames, 1, 1, EffectKind.NoiseReduction);
        var track = project.Tracks[0];
        var input = track.Clips[0];
        AudioClip Clip(long start, long length) => input with { Id = Guid.NewGuid(), Start = start, Length = length };
        project = project with { Tracks = [track with
        {
            Clips = [Clip(4095, 3), Clip(133, 3900), Clip(0, 2011), Clip(8193, 58),
                Clip(17500, 500), Clip(16901, 910), Clip(16901, 912)]
        }] };
        using var plan = new RenderPlan(project, _ => source);
        var expected = new float[plan.Duration * 2];
        plan.Render(0, expected);
        for (var repeat = 0; repeat < 2; repeat++)
        {
            var at = 0;
            AudioExporter.RenderBlocks(plan, default, block =>
            {
                Assert.True(block.SequenceEqual(expected.AsSpan(at, block.Length)));
                at += block.Length;
            }, null);
            Assert.Equal(expected.Length, at);
        }
    }

    [Fact]
    public void IndependentNormalizersMatchSerialIncludingPrefixesAndCacheReuse()
    {
        const int frames = 18037;
        var project = Workload(frames, 4, 3, EffectKind.Compressor);
        var normal = new EffectSpec(EffectKind.Normalizer, .71f);
        project = project with { Tracks = [.. project.Tracks.Select(t => t with
        {
            Effects = t.Effects.Add(normal),
            Clips = [.. t.Clips.Select(c => c with { Effects = c.Effects.Insert(1, normal).Add(normal) })]
        })] };
        using var source = SignalBuffer(frames);
        using var wrapper = new AudioBuffer(new SerialSource(source.Source), source.Waveform);
        using var serial = new RenderPlan(project, _ => wrapper);
        using var parallel = new RenderPlan(project, _ => source);
        Assert.Equal(28, parallel.NormalizationAnalysisCount);
        var expected = new float[parallel.Duration * 2];
        var actual = new float[expected.Length];
        serial.Render(0, expected);
        parallel.Render(0, actual);
        Assert.True(actual.AsSpan().SequenceEqual(expected));
        using var cached = new RenderPlan(project, _ => source, previous: parallel);
        Assert.Equal(0, cached.NormalizationAnalysisCount);
        cached.Render(0, actual);
        Assert.True(actual.AsSpan().SequenceEqual(expected));
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(22050)]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(192000)]
    public void StereoRNNoiseMatchesSerialChannelsAtPartialBatchBoundaries(int rate)
    {
        var frames = rate / 2 + 11;
        using var source = new AudioBuffer(new DecodedAudio(new(rate, 2),
            Enumerable.Range(0, frames * 2).Select(i => .25f * MathF.Cos(i * .13f)).ToArray()));
        var project = Chain(TestProjects.Create(frames) with { SampleRate = rate }, false,
            BuiltInEffects.Create(EffectKind.RNNoise));
        var result = new float[frames * 2];
        var expected = new float[result.Length];
        void Render(float[] output)
        {
            using var cache = new PluginRenderCache(new GainRenderer());
            using var plan = cache.Prepare(project, _ => source);
            plan.Render(0, output);
        }
        OfflineWork.Run(2, i => { if (i == 0) Render(expected); }, default);
        Render(result);
        Assert.True(expected.AsSpan().SequenceEqual(result));
    }

    [Fact]
    public void MixedChainsPreserveNativeThreadAndCallOrder()
    {
        var caller = Environment.CurrentManagedThreadId;
        var calls = new List<float>();
        using var root = new PluginRenderCache(new OrderedRenderer(caller, calls));
        using var source = SignalBuffer(12017);
        var project = Workload(12017, 3, 3, EffectKind.RNNoise);
        project = project with { Tracks = [.. project.Tracks.Select((track, i) => track with
        {
            Clips = track.Clips.SetItem(2, track.Clips[2] with { Effects = [Plugin(i + 1)] }),
            Effects = track.Effects.Add(Plugin(i + 4))
        })] };
        using var plan = root.Prepare(project, _ => source);
        Assert.Equal(new float[] { 1, 4, 2, 5, 3, 6 }, calls);
    }

    private sealed class OrderedRenderer(int caller, List<float> calls) : IPluginAudioRenderer
    {
        public void Process(PluginSpec specification, IPluginAudioStream audio)
        {
            Assert.Equal(caller, Environment.CurrentManagedThreadId);
            calls.Add(BitConverter.ToSingle(Convert.FromBase64String(specification.State)));
        }
    }

    [Fact]
    public async Task CancellingParallelBakesRetainsWorkingIndexAndReleasesStagedBuffers()
    {
        using var directory = new TempDirectory();
        var storage = new AudioStorage(directory.Path);
        using var root = new PluginRenderCache(new GainRenderer());
        using var cache = root.Fork(storage);
        using var source = SignalBuffer(48000 * 3);
        var original = Chain(TestProjects.Create(1024), false, Plugin());
        using var working = cache.Prepare(original, _ => source);
        var before = storage.ResidentBytes;
        using var cancel = new CancellationTokenSource();
        var project = Workload(48000 * 3, 2, 4, EffectKind.RNNoise);
        var build = Task.Run(() => cache.Prepare(project, _ => source, cancellationToken: cancel.Token));
        var started = SpinWait.SpinUntil(() => storage.ResidentBytes > before, 5000);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => build);
        Assert.True(started);
        Assert.Equal(before, storage.ResidentBytes);
        using var reused = cache.Prepare(original, _ => source);
        Assert.Equal(1, storage.Reuses);
    }

    [Fact]
    public void OfflineJobsPropagateFailureAfterJoiningWorkers()
    {
        var active = 0;
        Assert.Throws<IOException>(() => OfflineWork.Run(12, i =>
        {
            Interlocked.Increment(ref active);
            try
            {
                if (i == 1) throw new IOException();
                Thread.SpinWait(500);
            }
            finally { Interlocked.Decrement(ref active); }
        }, default));
        Assert.Equal(0, active);
    }
}
