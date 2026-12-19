using System.Runtime.InteropServices;
using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Plugins;
using Xunit;

namespace AudioNest.Tests;

public sealed partial class PluginTests
{
    [Fact]
    public void DiskPassesRespectAnalysisNativeAndCheckpointBoundaries()
    {
        var gain = new EffectSpec(EffectKind.Gain, .73f);
        var amp = BuiltInEffects.Create(EffectKind.Amplifier);
        var clip = BuiltInEffects.Create(EffectKind.HardLimiter);
        var echo = BuiltInEffects.Create(EffectKind.Echo);
        EffectSpec[] chain = [gain, amp, clip, gain, Plugin(), gain, BuiltInEffects.Create(EffectKind.Normalizer),
            BuiltInEffects.Create(EffectKind.RNNoise), amp, echo, gain, BuiltInEffects.Create(EffectKind.Reverb)];

        Assert.Equal(4, PluginRenderCache.PassEnd(chain, 0, true));
        Assert.Equal(5, PluginRenderCache.PassEnd(chain, 4, false));
        Assert.Equal(6, PluginRenderCache.PassEnd(chain, 5, false));
        Assert.Equal(7, PluginRenderCache.PassEnd(chain, 6, false));
        Assert.Equal(8, PluginRenderCache.PassEnd(chain, 7, false));
        Assert.Equal(10, PluginRenderCache.PassEnd(chain, 8, true));
        Assert.Equal(11, PluginRenderCache.PassEnd(chain, 8, false));
        Assert.Equal(19, PluginRenderCache.PassEnd(Enumerable.Repeat(gain, 100).ToArray(), 3, false));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void GroupedDiskProcessingMatchesSeparateRamPasses(bool track, bool transient)
    {
        using var temp = new TempDirectory();
        // Exercise both a zero asset limit and a budget-driven spill.
        var storage = transient ? new AudioStorage(temp.Path, memoryBudget: 0) : new AudioStorage(temp.Path, 0);
        const int frames = 3 * SpoolAudioStream.DiskFrames + 39;
        using var source = SignalBuffer(frames + 137);
        var project = TestProjects.Create(frames + 137);
        var row = project.Tracks[0];
        var clip = row.Clips[0] with { SourceOffset = 137, Length = frames, Start = 89, Volume = .77f };
        project = project with { Tracks = [row with { Clips = [clip], Layout = TrackChannelLayout.Mono }] };
        var package = EffectPackages.Apply(new(Guid.NewGuid(), "Disk pass", "",
            [new(EffectKind.Gain, 1.4f), Plugin(7) with { Bypassed = true }, new(EffectKind.Amplifier, -2),
                new(EffectKind.HardLimiter, .12f), BuiltInEffects.Create(EffectKind.Compressor)]));
        // Place the plugin far enough into the chain for a prefix checkpoint
        // even when the entire pass takes less than the timing threshold.
        AudioProject WithGain(float gain) => Chain(project, track, package, Plugin(.8f),
            new(EffectKind.Echo, 12), new(EffectKind.Gain, gain), BuiltInEffects.Create(EffectKind.NoiseReduction),
            new(EffectKind.Normalizer, .6f), new(EffectKind.Reverb, .3f), Plugin(.87f),
            new(EffectKind.Gain, .91f), new(EffectKind.Amplifier, -1));

        var renderer = new GainRenderer();
        using var root = new PluginRenderCache(renderer);
        using (var cache = root.Fork(storage, transient ? AudioPreparation.Transient : AudioPreparation.Edit))
        {
            foreach (var gain in new[] { .82f, .53f })
            {
                var next = WithGain(gain);
                using var reference = new PluginRenderCache(new GainRenderer());
                using var ram = reference.Prepare(next, _ => source);
                using var disk = cache.Prepare(next, _ => source);
                var expected = Render(ram, (int)next.Duration);
                var actual = Render(disk, (int)next.Duration);
                Assert.Contains(expected, s => s != 0);
                Assert.True(MemoryMarshal.AsBytes(expected.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(actual.AsSpan())));
            }
            // A slow first pass can earn a checkpoint before the first plugin
            // instead of after it. Both choices must resume the correct prefix.
            Assert.InRange(renderer.Calls, transient ? 4 : 3, 4);
            Assert.Equal(transient ? 0 : 1, storage.Checkpoints.Hits);
        }
        Assert.Equal(0, storage.LiveBuffers);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Theory]
    [InlineData(8000)]
    [InlineData(22050)]
    [InlineData(44100)]
    [InlineData(48000)]
    [InlineData(192000)]
    public void DiskWindowsPreserveRNNoiseOverlapsAndPartialOutput(int rate)
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, 0);
        const int frames = 2 * SpoolAudioStream.DiskFrames + 17;
        using var source = new AudioBuffer(new DecodedAudio(new(rate, 2),
            Enumerable.Range(0, frames * 2).Select(i => .35f * MathF.Sin(i * .23f)).ToArray()));
        var project = Chain(TestProjects.Create(frames) with { SampleRate = rate }, false,
            BuiltInEffects.Create(EffectKind.RNNoise), new(EffectKind.Amplifier, -1), new(EffectKind.Gain, .91f));
        using var root = new PluginRenderCache(new GainRenderer());
        using var cache = root.Fork(storage, AudioPreparation.Transient);
        using var disk = cache.Prepare(project, _ => source);
        using var ram = root.Prepare(project, _ => source);
        Assert.True(Render(ram, frames).AsSpan().SequenceEqual(Render(disk, frames)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32)]
    [InlineData(8255)]
    public void SequentialDiskWindowsKeepDelayedWritesIndependentOfInput(int latency)
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, 0);
        const int frames = 3 * SpoolAudioStream.DiskFrames + 1;
        using var spool = storage.CreateBake(new(48000, 2), frames);
        var samples = Enumerable.Range(1, frames * 2).Select(n => (float)n).ToArray();
        spool.Append(samples);
        var stream = new SpoolAudioStream(spool, 48000, default);
        stream.RunSequential(audio =>
        {
            var scratch = new float[AudioBlock.Frames * 2];
            for (var start = 0; start < frames + latency; start += AudioBlock.Frames)
            {
                if (start < frames)
                {
                    var read = scratch.AsSpan(0, Math.Min(frames - start, AudioBlock.Frames) * 2);
                    audio.Read(start, read);
                    Assert.True(read.SequenceEqual(samples.AsSpan(start * 2, read.Length)));
                }
                var from = Math.Max(0, start - latency);
                var to = Math.Min(frames, start + AudioBlock.Frames - latency);
                if (to <= from) continue;
                var output = scratch.AsSpan(0, (to - from) * 2);
                for (var i = 0; i < output.Length; i++) output[i] = -samples[from * 2 + i];
                audio.Write(from, output);
            }
        });
        using var completed = spool.CompleteBake(default);
        var result = new float[samples.Length];
        completed.Source.Offline.Read(0, result);
        for (var i = 0; i < result.Length; i++) Assert.Equal(-samples[i], result[i]);
    }

    [Fact]
    public void GroupedPassRejectsIntermediateOverflowBeforeClipping()
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, 0);
        using var root = new PluginRenderCache(new GainRenderer());
        using var cache = root.Fork(storage);
        const int frames = SpoolAudioStream.DiskFrames + 3;
        var samples = new float[frames * 2];
        samples[^1] = float.MaxValue;
        using var source = new AudioBuffer(new DecodedAudio(new(48000, 2), samples));
        var project = Chain(TestProjects.Create(frames), false, Plugin(1), new(EffectKind.Gain, 2),
            new(EffectKind.HardLimiter, .8f));
        var error = Assert.Throws<InvalidDataException>(() => cache.Prepare(project, _ => source));
        Assert.Contains("non-finite", error.Message);
        Assert.False(cache.HasCurrentBakes);
        Assert.Equal(0, storage.LiveBuffers);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public void DiskPassesObserveCancellationBeforeWritingPendingAudio()
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, 0);
        const int frames = SpoolAudioStream.DiskFrames + 1;
        using var spool = storage.CreateBake(new(48000, 2), frames);
        spool.Append(new float[frames * 2]);
        using var cancel = new CancellationTokenSource();
        var audio = new SpoolAudioStream(spool, 48000, cancel.Token);
        var calls = 0;
        Assert.ThrowsAny<OperationCanceledException>(() => audio.VisitBuiltIns(block =>
        {
            Assert.Equal(AudioBlock.Frames * 2, block.Length);
            block.Fill(1);
            if (++calls == 2) cancel.Cancel();
        }, write: true));
        Assert.Equal(2, calls);
        using var stop = new CancellationTokenSource();
        var sequential = new SpoolAudioStream(spool, 48000, stop.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => sequential.RunSequential(stream =>
        {
            stream.Write(0, [1, 1]);
            stop.Cancel();
        }));
        var samples = new float[frames * 2];
        spool.Read(0, samples);
        Assert.True(samples.AsSpan().IndexOfAnyExcept(0f) < 0);
    }
}
