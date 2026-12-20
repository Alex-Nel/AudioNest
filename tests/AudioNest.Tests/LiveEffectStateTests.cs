using System.Runtime.InteropServices;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Audio.Effects;
using AudioNest.Domain;
using AudioNest.Hardware;
using Xunit;

namespace AudioNest.Tests;

public sealed class LiveEffectStateTests
{
    private const int Rate = 8000;
    private static readonly PcmFormat Format = new(Rate, 2);

    private static void EqualBits(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual) =>
        Assert.True(MemoryMarshal.AsBytes(expected).SequenceEqual(MemoryMarshal.AsBytes(actual)));

    private static EffectSpec Delay(EffectKind kind) => kind == EffectKind.Echo
        ? new(kind, 31, Mix: .73f, Feedback: .57f)
        : new(kind, .35f, Mix: .8f, Damping: .46f);

    private static AudioBuffer Signal(int frames)
    {
        var samples = new float[frames * 2];
        for (var i = 0; i < samples.Length; i++)
            if (i < 1901 || i > 19000)
                samples[i] = 1.1f * MathF.Sin(i * .137f) + .2f * MathF.Cos(i * .071f);
        return new(new DecodedAudio(Format, samples));
    }

    [Theory]
    [InlineData(EffectKind.Echo, false)]
    [InlineData(EffectKind.Echo, true)]
    [InlineData(EffectKind.Reverb, false)]
    [InlineData(EffectKind.Reverb, true)]
    public void RapidEditsDuringSignalTailAndSilenceMatchIndependentCopies(EffectKind kind, bool onTrack)
    {
        const int frames = 14000;
        using var buffer = Signal(frames);
        using var backend = new FakeBackend();
        using var transport = new AudioTransport(backend);
        var project = TestProjects.Create(frames) with { SampleRate = Rate };
        var row = project.Tracks[0];
        var clip = row.Clips[0];
        EffectSpec[] chain = [BuiltInEffects.Create(EffectKind.NoiseReduction),
            BuiltInEffects.Create(EffectKind.Compressor), Delay(kind), BuiltInEffects.Create(EffectKind.Limiter)];
        project = project with { Tracks = [onTrack ? row with { Effects = [.. chain] }
            : row with { Clips = [clip with { Effects = [.. chain] }] }] };
        transport.SetPlan(new RenderPlan(project, _ => buffer));
        transport.Play();
        var reference = new RenderPlan(project, _ => buffer);
        try
        {
            var at = 0;
            foreach (var count in new[] { 117, 213, 601, 427, 1011, 2379, 2551, 1943, 237, 3941 })
            {
                if (at > 0)
                {
                    // The intermediate graph has no delay and never runs. The
                    // transport must continue from the last audible execution.
                    var unused = TestProjects.Create(frames) with { SampleRate = Rate };
                    transport.UpdatePlan(new RenderPlan(unused, _ => buffer, previous: transport.CurrentPlan));
                    project = ProjectEdits.UpdateTrack(project, row.Id, t => t with { Pan = t.Pan > 0 ? -.35f : .62f });
                    if (!onTrack && at == 330)
                        project = ProjectEdits.UpdateClip(project, clip.Id, c => c with { Volume = .62f });
                    transport.UpdatePlan(new RenderPlan(project, _ => buffer, previous: transport.CurrentPlan));
                    var copy = new RenderPlan(project, _ => buffer);
                    copy.AdoptStateFrom(reference);
                    reference.Dispose();
                    reference = copy;
                }

                var expected = new float[count * 2];
                reference.Render(at, expected);
                EqualBits(expected, backend.Output!.Pull(count));
                at += count;
                Assert.Equal(at, transport.Position);
            }
        }
        finally { reference.Dispose(); }
    }

    [Theory]
    [InlineData(EffectKind.Echo)]
    [InlineData(EffectKind.Reverb)]
    [InlineData(EffectKind.NoiseReduction)]
    public void ExchangedHistoryIsExclusiveAndSurvivesRetiredPlanReset(EffectKind kind)
    {
        const int frames = 12000;
        using var buffer = Signal(frames);
        var project = TestProjects.Create(frames) with { SampleRate = Rate };
        var row = project.Tracks[0];
        var spec = kind == EffectKind.NoiseReduction ? BuiltInEffects.Create(kind) : Delay(kind);
        // A track normalizer exposes the prepared clip for the ownership check.
        project = project with { Tracks = [row with
        {
            Effects = [new(EffectKind.Normalizer, .8f)],
            Clips = [row.Clips[0] with { Effects = [spec] }]
        }] };
        IAudioProcessor Processor(RenderPlan plan) => plan.Analyses[(row.Id, true, 0)].Clips[0].Effects[0];
        using var original = new RenderPlan(project, _ => buffer);
        original.Render(0, new float[1482]);
        using var independent = new RenderPlan(project, _ => buffer, previous: original);
        independent.AdoptStateFrom(original);
        Assert.False(Processor(original).CanSkipSilence);
        using var next = new RenderPlan(project, _ => buffer, previous: original);
        Assert.True(Processor(next).CanSkipSilence);
        next.TakeLiveStateFrom(original);
        Assert.True(Processor(original).CanSkipSilence);
        Assert.False(Processor(next).CanSkipSilence);

        // Reuse and clear the donor's storage. Any aliased arrays would
        // corrupt the transferred history before the next block.
        original.Render(741, new float[300]);
        original.Reset();
        var expected = new float[(frames - 741) * 2];
        var actual = new float[expected.Length];
        independent.Render(741, expected);
        next.Render(741, actual);
        EqualBits(expected, actual);
    }

    [Theory]
    [InlineData(EffectKind.Echo)]
    [InlineData(EffectKind.Reverb)]
    [InlineData(EffectKind.NoiseReduction)]
    public void RepeatedLeavesAndReorderedPackagesRetainFirstMatchSemantics(EffectKind kind)
    {
        using var buffer = Signal(2500);
        var project = TestProjects.Create(2500) with { SampleRate = Rate };
        var row = project.Tracks[0];
        var spec = kind == EffectKind.NoiseReduction ? BuiltInEffects.Create(kind) : Delay(kind);
        var gain = new EffectSpec(EffectKind.Gain, .6f);
        var group = EffectPackages.Apply(new(Guid.NewGuid(), "Group", "", [gain, spec]));
        var repeated = group.Package!.Effects[1];
        project = project with { Tracks = [row with { Effects = [group, repeated] }] };
        var changed = ProjectEdits.UpdateTrack(project, row.Id, t => t with
        {
            Effects = [repeated, gain, group, repeated]
        });
        using var first = new RenderPlan(project, _ => buffer);
        first.Render(0, new float[1526]);
        using var independent = new RenderPlan(changed, _ => buffer);
        independent.AdoptStateFrom(first);
        using var live = new RenderPlan(changed, _ => buffer, previous: first);
        live.TakeLiveStateFrom(first);
        var expected = new float[3100];
        var actual = new float[3100];
        independent.Render(763, expected);
        live.Render(763, actual);
        EqualBits(expected, actual);
    }

    [Theory]
    [InlineData("layout")]
    [InlineData("replacement")]
    [InlineData("reprocess")]
    public void IneligibleLiveEditsStartWithoutStaleEchoes(string edit)
    {
        using var backend = new FakeBackend();
        using var transport = new AudioTransport(backend);
        var samples = new float[1024];
        samples[0] = samples[1] = .5f;
        using var buffer = new AudioBuffer(new DecodedAudio(Format, samples));
        var project = TestProjects.Create(512) with { SampleRate = Rate };
        var echo = new EffectSpec(EffectKind.Echo, 20, Mix: 1);
        var row = project.Tracks[0] with { Effects = [echo] };
        project = project with { Tracks = [row] };
        transport.SetPlan(new RenderPlan(project, _ => buffer));
        transport.Play();
        backend.Output!.Pull(100);
        var next = edit switch
        {
            "layout" => row with { Layout = TrackChannelLayout.Mono },
            "replacement" => row with { Effects = [echo with { }] },
            _ => row
        };
        transport.UpdatePlan(new RenderPlan(project with { Tracks = [next] }, _ => buffer, previous: transport.CurrentPlan)
        {
            ResetOnHandoff = edit == "reprocess"
        });
        Assert.True(AudioBlock.IsSilent(backend.Output.Pull(180)));
    }

    [Fact]
    public async Task ReprocessStillResetsLiveStateWhenAnEditArrivesBeforeTheNextCallback()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var samples = new float[1024];
        samples[0] = samples[1] = .5f;
        samples[240] = samples[241] = .25f;
        engine.Media.Add(TestProjects.AssetId, new AudioBuffer(new DecodedAudio(Format, samples)));
        var project = TestProjects.Create(512) with { SampleRate = Rate };
        var track = project.Tracks[0] with { Effects = [new(EffectKind.Echo, 20, Mix: 1, Feedback: 0)] };
        project = project with { Tracks = [track] };
        engine.Publish(engine.Prepare(project), false);
        engine.Transport.Play();
        backend.Output!.Pull(100);

        engine.Publish(await engine.PrepareAsync(project, mode: AudioPreparation.Reprocess), true);
        engine.Preview(project with { Tracks = [track with { Pan = .25f }] });
        // The first impulse was before the reset. Its echo at frame 160 must be gone.
        Assert.True(AudioBlock.IsSilent(backend.Output.Pull(100)));
        engine.Preview(project);
        // The second impulse was after the reset. Its echo at frame 280 must survive.
        Assert.Equal(.25f, backend.Output.Pull(100)[160]);
    }

    [Fact]
    public void ReorderedClipsKeepTheirOwnHistoryAndNewNormalizationGains()
    {
        using var backend = new FakeBackend();
        using var transport = new AudioTransport(backend);
        var samples = new float[1024];
        samples[0] = samples[1] = .5f;
        using var buffer = new AudioBuffer(new DecodedAudio(Format, samples));
        var project = TestProjects.Create(512) with { SampleRate = Rate };
        var row = project.Tracks[0];
        var left = row.Clips[0] with
        {
            Pan = -1, Volume = .5f,
            Effects = [new(EffectKind.Echo, 20, Feedback: 0, Mix: 1), new(EffectKind.Normalizer, .25f)]
        };
        var right = left with { Id = Guid.NewGuid(), Pan = 1, Volume = 1 };
        project = project with { Tracks = [row with { Clips = [left, right] }] };
        transport.SetPlan(new RenderPlan(project, _ => buffer));
        transport.Play();
        backend.Output!.Pull(100);
        var edit = project with { Tracks = [row with { Clips = [right, left with { Volume = .25f }] }] };
        var next = new RenderPlan(edit, _ => buffer, previous: transport.CurrentPlan);
        Assert.Equal(1, next.NormalizationAnalysisCount);
        transport.UpdatePlan(next);

        // At frame 160 the old left echo (.25) meets the new gain (2).
        var block = backend.Output.Pull(128);
        Assert.Equal(.5f, block[120]);
        Assert.Equal(.25f, block[121]);
    }

    private sealed class CounterFactory : IAudioEffectFactory
    {
        public IAudioProcessor Create(EffectSpec description, PcmFormat format) => new Counter();

        private sealed class Counter : IAudioProcessor
        {
            private int _blocks;

            public void Process(Span<float> samples) => samples.Fill(++_blocks * .125f);
            public void Reset() => _blocks = 0;
            public void CopyStateFrom(IAudioProcessor previous) => _blocks = ((Counter)previous)._blocks;
        }
    }

    [Fact]
    public void CustomFactoriesRetainTheirCopyContractEvenForGainDescriptions()
    {
        var project = TestProjects.Create(1024);
        var row = project.Tracks[0];
        project = project with { Tracks = [row with { Effects = [new(EffectKind.Gain, 1)] }] };
        using var buffer = TestProjects.Buffer(1024);
        var factory = new CounterFactory();
        using var old = new RenderPlan(project, _ => buffer, factory);
        using var next = new RenderPlan(project, _ => buffer, factory, old);
        var block = new float[128];
        old.Render(0, block);
        next.TakeLiveStateFrom(old);
        next.Render(64, block);
        Assert.Equal(.25f, block[0]);
        old.Render(64, block);
        Assert.Equal(.25f, block[0]);
    }

    [Fact]
    [Trait("Category", "AudioAllocation")]
    public void RepeatedLiveTransfersAllocateNothingOnTheAudioThread()
    {
        using var buffer = Signal(12000);
        using var backend = new FakeBackend();
        using var transport = new AudioTransport(backend);
        var project = TestProjects.Create(12000) with { SampleRate = Rate };
        var row = project.Tracks[0];
        project = project with { Tracks = [row with
        {
            Effects = [Delay(EffectKind.Reverb), BuiltInEffects.Create(EffectKind.Limiter)],
            Clips = [row.Clips[0] with { Effects = [BuiltInEffects.Create(EffectKind.NoiseReduction),
                Delay(EffectKind.Echo), BuiltInEffects.Create(EffectKind.Compressor)] }]
        }] };
        transport.SetPlan(new RenderPlan(project, _ => buffer));
        transport.Play();
        var block = new float[256];
        backend.Output!.Pull(block);
        for (var i = 0; i < 36; i++)
        {
            var next = ProjectEdits.UpdateTrack(project, row.Id, t => t with { Pan = i % 2 == 0 ? .2f : -.2f });
            transport.UpdatePlan(new RenderPlan(next, _ => buffer, previous: transport.CurrentPlan));
            var before = GC.GetAllocatedBytesForCurrentThread();
            backend.Output.Pull(block);
            Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        }
    }
}
