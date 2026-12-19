using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Plugins;
using Xunit;

namespace AudioNest.Tests;

public sealed partial class PluginTests
{
    [Theory]
    [InlineData("muted")]
    [InlineData("solo")]
    [InlineData("muted solo")]
    [InlineData("clip")]
    public async Task ExcludedChainsNeedNoMediaOrWorkerAndStillSetTheTimelineEnd(string exclusion)
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new GainRenderer { Fail = true };
        using var engine = new AudioEngine(backend, new PluginRenderCache(renderer),
            new AudioLibrary(backend, new(temp.Path, 0)));
        var package = EffectPackages.Apply(new(Guid.NewGuid(), "Voice", "",
            [Plugin(), BuiltInEffects.Create(EffectKind.RNNoise), new(EffectKind.Normalizer, .8f)]));
        var project = TestProjects.Create(50, (long)int.MaxValue + 100);
        var row = project.Tracks[0];
        var clip = row.Clips[0] with { Muted = exclusion == "clip", Effects = [package] };
        var hidden = row with
        {
            Muted = exclusion is "muted" or "muted solo", Solo = exclusion == "muted solo",
            Effects = exclusion == "clip" ? [] : [package], Clips = [clip]
        };
        var other = new AudioTrack { Solo = exclusion == "solo" };
        if (hidden.Solo) other = other with { Effects = [Plugin()] };
        project = project with { Tracks = [hidden, other] };

        // There is deliberately no library entry for the excluded source.
        Assert.False(engine.NeedsWorker(project));
        using var sync = engine.Prepare(project);
        using var asyncPlan = await engine.PrepareAsync(project);
        using var rebuilt = await engine.PrepareAsync(project, mode: AudioPreparation.Reprocess);
        using var direct = new PluginRenderCache(renderer);
        using var raw = direct.Prepare(project, _ => throw new InvalidOperationException("Unused asset"));
        foreach (var plan in new[] { sync, asyncPlan, rebuilt, raw })
        {
            Assert.Null(plan.PluginCache);
            Assert.Equal(project.Duration, plan.Duration);
            Assert.Equal(0, plan.NormalizationAnalysisCount);
            Assert.Empty(plan.PlaybackQueues);
            Assert.All(Render(plan, 50, clip.Start), sample => Assert.Equal(0, sample));
        }
        Assert.False(direct.HasCurrentBakes);
        Assert.Equal(0, renderer.Calls);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExclusionKeepsUnchangedBakesButNeverSubstitutesThemIntoTheMix(bool otherPlugin)
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new GainRenderer();
        using var engine = new AudioEngine(backend, new PluginRenderCache(renderer),
            new AudioLibrary(backend, new(temp.Path, 0)));
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(100, .125f));
        var project = Chain(TestProjects.Create(100), false, Plugin());
        var track = project.Tracks[0] with { Effects = [Plugin()] };
        var other = new AudioTrack
        {
            Clips = [track.Clips[0] with { Id = Guid.NewGuid(), Effects = [] }],
            Effects = otherPlugin ? [Plugin()] : []
        };
        project = project with { Tracks = [track, other] };
        var solo = project with { Tracks = [track, other with { Solo = true }] };
        engine.Publish(await engine.PrepareAsync(project), false);
        var calls = otherPlugin ? 3 : 2;
        Assert.Equal(calls, renderer.Calls);

        for (var i = 0; i < 2; i++)
        {
            Assert.False(engine.NeedsWorker(solo));
            var excluded = i == 0 ? engine.Prepare(solo) : await engine.PrepareAsync(solo);
            Assert.Equal(otherPlugin ? 1 : 0, excluded.DiskVoices.Length);
            Assert.All(Render(excluded, 100), sample => Assert.Equal(otherPlugin ? .25f : .125f, sample));
            engine.Publish(excluded, false);
            Assert.False(engine.NeedsWorker(project));
            var restored = engine.Prepare(project);
            Assert.All(Render(restored, 100), sample => Assert.Equal(otherPlugin ? .75f : .625f, sample));
            engine.Publish(restored, false);
        }
        Assert.Equal(calls, renderer.Calls);

        // Reprocess discards the old cache even for currently excluded tracks.
        engine.Publish(await engine.PrepareAsync(solo, mode: AudioPreparation.Reprocess), false);
        Assert.Equal(calls + (otherPlugin ? 1 : 0), renderer.Calls);
        Assert.True(engine.NeedsWorker(project));
        engine.Publish(engine.Prepare(new AudioProject()), false);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("catalog")]
    [InlineData("layout")]
    [InlineData("effects")]
    public async Task UnmuteRechecksChangesMadeWhileHidden(string change)
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var registry = new PluginRegistry(temp.Path);
        var renderer = new GainRenderer();
        using var engine = new AudioEngine(backend, new PluginRenderCache(renderer, registry),
            new AudioLibrary(backend, new(temp.Path, 0)));
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(100, .125f));
        var project = Chain(TestProjects.Create(100), false, Plugin());
        var track = project.Tracks[0] with { Effects = [Plugin()] };
        engine.Publish(engine.Prepare(project with { Tracks = [track] }), false);
        var muted = track with { Muted = true };
        engine.Publish(engine.Prepare(project with { Tracks = [muted] }), false);
        switch (change)
        {
            case "source": engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(100, .0625f)); break;
            case "catalog": registry.Merge([]); break;
            case "layout": muted = muted with { Layout = TrackChannelLayout.Mono }; break;
            case "effects": muted = muted with { Clips = [muted.Clips[0] with { Effects = [Plugin(3)] }] }; break;
        }
        engine.Preview(project with { Tracks = [muted] });
        Assert.Equal(2, renderer.Calls);
        var audible = project with { Tracks = [muted with { Muted = false }] };
        Assert.True(engine.NeedsWorker(audible));
        using var restored = await engine.PrepareAsync(audible);
        Assert.Equal(4, renderer.Calls);
        var expected = change switch { "source" => .25f, "effects" => .75f, _ => .5f };
        Assert.All(Render(restored, 100), sample => Assert.Equal(expected, sample));
    }

    [Fact]
    public async Task LeavingSoloPreparesDeferredRNNoiseAndNormalizationLikeAFreshRender()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend, new PluginRenderCache(new GainRenderer()));
        const int frames = 7319;
        var samples = new float[frames * 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = .25f * MathF.Sin(i * .08f);
        using var source = new AudioBuffer(new DecodedAudio(new(48000, 2), samples));
        engine.Media.Add(TestProjects.AssetId, source);
        var package = EffectPackages.Apply(new(Guid.NewGuid(), "Speech", "", [BuiltInEffects.Create(EffectKind.RNNoise)]));
        var project = Chain(TestProjects.Create(frames), false, package);
        var speech = project.Tracks[0] with { Effects = [new(EffectKind.Normalizer, .6f)] };
        var other = new AudioTrack { Solo = true };
        var solo = project with { Tracks = [other, speech] };
        Assert.False(engine.NeedsWorker(solo));
        engine.Publish(engine.Prepare(solo), false);
        Assert.Equal(0, engine.Diagnostics.Snapshot().Bakes);

        var mix = solo with { Tracks = [other with { Solo = false }, speech] };
        Assert.True(engine.NeedsWorker(mix));
        var audible = await engine.PrepareAsync(mix);
        engine.Publish(audible, false);
        Assert.Equal(1, audible.NormalizationAnalysisCount);
        Assert.Equal(1, engine.Diagnostics.Snapshot().Bakes);
        using var fresh = new PluginRenderCache(new GainRenderer());
        using var reference = fresh.Prepare(mix, _ => source);
        Assert.Equal(Render(reference, frames), Render(audible, frames));

        engine.Publish(engine.Prepare(solo), false);
        Assert.False(engine.NeedsWorker(mix));
        engine.Publish(engine.Prepare(mix), false);
        Assert.Equal(1, engine.Diagnostics.Snapshot().Bakes);
    }

    [Fact]
    public async Task MutedInputsDoNotInvalidateAnActiveTrackBakeUntilTheMixOrDurationChanges()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new GainRenderer();
        using var engine = new AudioEngine(backend, new PluginRenderCache(renderer),
            new AudioLibrary(backend, new(temp.Path, 0)));
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(100, .125f));
        var project = Chain(TestProjects.Create(100), true, Plugin());
        var track = project.Tracks[0];
        var input = track.Clips[0];
        var asset = new AudioAsset(Guid.NewGuid(), "unloaded.wav", 100);
        var muted = input with { Id = Guid.NewGuid(), AssetId = asset.Id, Muted = true, Effects = [Plugin()] };
        project = project with { Assets = [.. project.Assets, asset], Tracks = [track with { Clips = [muted, input] }] };
        engine.Publish(await engine.PrepareAsync(project), false);
        muted = muted with { Effects = [Plugin(3)], Volume = .5f };
        var edit = project with { Tracks = [track with { Clips = [input, muted] }] };
        Assert.False(engine.NeedsWorker(edit));
        engine.Publish(engine.Prepare(edit), false);
        Assert.Equal(1, renderer.Calls);

        var longer = ProjectEdits.UpdateClip(edit, muted.Id, c => c with { Start = 50 });
        Assert.True(engine.NeedsWorker(longer));
        using var extended = await engine.PrepareAsync(longer);
        Assert.Equal(2, renderer.Calls);
        Assert.Equal(150, extended.Duration);
        Assert.Equal(.25f, Render(extended, 1)[0]);
        Assert.Equal(0, Render(extended, 1, 149)[0]);

        engine.Media.Add(asset.Id, TestProjects.Buffer(100, .125f));
        var audible = ProjectEdits.UpdateClip(edit, muted.Id, c => c with { Muted = false });
        Assert.True(engine.NeedsWorker(audible));
        using var restored = await engine.PrepareAsync(audible);
        Assert.All(Render(restored, 100), sample => Assert.Equal(.625f, sample));
        Assert.Equal(4, renderer.Calls);
    }

    [Fact]
    public async Task MixdownKeepsGeneratedAudioAndProtectsExcludedSourcesWhileClipExportOverridesMute()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new Generator();
        using var engine = new AudioEngine(backend, new PluginRenderCache(renderer));
        var path = Path.Combine(temp.Path, "original.wav");
        File.WriteAllText(path, "protected");
        var project = Chain(TestProjects.Create(200, 300), false, Plugin());
        var clip = project.Tracks[0].Clips[0] with { Muted = true };
        var hidden = project.Tracks[0] with { Muted = true, Clips = [clip], Effects = [Plugin()] };
        var generator = new AudioTrack { Volume = 0, Effects = [Plugin()] };
        project = project with { Assets = [project.Assets[0] with { Path = path }], Tracks = [hidden, generator] };
        var output = Path.Combine(temp.Path, "export.wav");
        await engine.Export.ExportAsync(project, output, AudioFileFormat.Wav);
        var bytes = File.ReadAllBytes(output);
        Assert.Equal(44 + 500 * 4, bytes.Length);
        Assert.Equal((short)Math.Round(.05f * short.MaxValue), BitConverter.ToInt16(bytes, bytes.Length - 2));
        Assert.Equal(1, renderer.Calls);
        await Assert.ThrowsAsync<IOException>(() => engine.Export.ExportAsync(project, path, AudioFileFormat.Wav));
        Assert.Equal("protected", File.ReadAllText(path));

        engine.Media.Add(clip.AssetId, TestProjects.Buffer(200));
        var before = renderer.Calls;
        using var single = await engine.PrepareAsync(ClipExport.Create(project, clip.Id));
        Assert.Equal(before + 2, renderer.Calls);
        Assert.Equal(200, single.Duration);
        Assert.All(Render(single, 200), sample => Assert.Equal(.02f, sample));
    }

    [Fact]
    public async Task FailedOrCancelledUnmuteKeepsPlaybackAndHistoryUntilSuccessfulRetry()
    {
        using var backend = new FakeBackend();
        var renderer = new GainRenderer { Fail = true };
        using var engine = new AudioEngine(backend, new PluginRenderCache(renderer));
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(1000));
        var session = new ProjectSession();
        using var audio = new ProjectAudioSession(session, engine);
        var project = Chain(TestProjects.Create(1000), true, Plugin());
        var silent = project with { Tracks = [project.Tracks[0] with { Muted = true }] };
        session.Open(silent);
        engine.Transport.Play();
        Assert.Equal(0, backend.Output!.Pull(8)[0]);
        await Assert.ThrowsAsync<InvalidDataException>(() => audio.EditAsync("Unmute", project, true, default));
        using var cancel = new CancellationTokenSource();
        renderer.Fail = false;
        renderer.BeforeProcessing = cancel.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => audio.EditAsync("Unmute", project, true, cancel.Token));
        Assert.Same(silent, session.Project);
        Assert.False(session.CanUndo);
        Assert.True(engine.Transport.IsPlaying);
        Assert.Equal(0, backend.Output.Pull(8)[0]);
        renderer.BeforeProcessing = null;
        await audio.EditAsync("Unmute", project, true, default);
        Assert.Equal(.5f, backend.Output.Pull(8)[0]);
        Assert.Equal(24, engine.Transport.Position);
        audio.RestoreHistory(false);
        Assert.Same(silent, session.Project);
        audio.RestoreHistory(true);
        Assert.Same(project, session.Project);
        Assert.Equal(3, renderer.Calls);
    }
}
