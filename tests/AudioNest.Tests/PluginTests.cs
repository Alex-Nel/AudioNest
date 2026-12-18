using System.Collections.Immutable;
using System.Text.Json.Nodes;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Persistence;
using AudioNest.Plugins;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PluginUI.Host;
using PluginUI.Host.Catalog;
using Xunit;

namespace AudioNest.Tests;

public sealed partial class PluginTests
{
    private static EffectSpec Plugin(float gain = 2) => new(EffectKind.Plugin, 0,
        Plugin: new PluginSpec(PluginTechnology.Vst3, "test-gain", "Test Gain", "Tests", Convert.ToBase64String(BitConverter.GetBytes(gain))));
    private sealed class GainRenderer : IPluginAudioRenderer
    {
        public int Calls;
        public bool Fail;
        public bool LeftOnly;
        public Action? BeforeProcessing;
        public void Process(PluginSpec specification, IPluginAudioStream audio)
        {
            Calls++;
            BeforeProcessing?.Invoke();
            if (Fail) throw new InvalidDataException("Test plugin failed");
            var gain = BitConverter.ToSingle(Convert.FromBase64String(specification.State));
            audio.Transform(block =>
            {
                for (var i = 0; i < block.Length; i++)
                    block[i] = LeftOnly && i % 2 == 1 ? 0 : block[i] * gain;
            });
        }
    }
    private static AudioProject Chain(AudioProject project, bool track, params EffectSpec[] effects) => project with
    {
        Tracks = [project.Tracks[0] with
        {
            Effects = track ? effects.ToImmutableArray() : [],
            Clips = [project.Tracks[0].Clips[0] with { Effects = track ? [] : effects.ToImmutableArray() }]
        }]
    };
    // A muted clip on another track changes the timeline end without contributing audio.
    private static AudioProject Extend(AudioProject project, long frames)
    {
        var anchor = project.Tracks[0].Clips[0] with { Id = Guid.NewGuid(), Muted = true, Start = frames - 1, Length = 1 };
        return project with { Tracks = [project.Tracks[0], new AudioTrack { Clips = [anchor] }] };
    }

    private sealed class Generator : IPluginAudioRenderer
    {
        public int Calls;
        public void Process(PluginSpec specification, IPluginAudioStream audio)
        {
            Calls++;
            // Both early samples and output during silence depend on the render length.
            audio.Transform(block => block.Fill(audio.FrameCount / 10000f));
        }
    }

    [Fact]
    public void DurationChangesKeepTwoExactPluginRendersAndReleaseDiskLeases()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new Generator();
        using (var engine = new AudioEngine(backend, new PluginRenderCache(renderer),
            new AudioLibrary(backend, new(temp.Path, 0))))
        {
            engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer());
            var project = Chain(TestProjects.Create(), true, Plugin());
            void Check(int duration, bool reuse, int calls)
            {
                var next = Extend(project, duration);
                Assert.Equal(!reuse, engine.NeedsWorker(next));
                var plan = engine.Prepare(next);
                Assert.Equal(duration, plan.Duration);
                Assert.All(Render(plan, duration), sample => Assert.Equal(duration / 10000f, sample));
                Assert.Equal(calls, renderer.Calls);
                engine.Publish(plan, false);
            }

            Check(1200, false, 1);
            Check(2501, false, 2);
            Check(1200, true, 2);
            Check(2501, true, 2);
            Check(713, false, 3);
            Check(1200, false, 4); // Oldest length was evicted.
            project = project with { Tracks = [project.Tracks[0] with { Volume = .75f }] };
            Check(713, false, 5);
            Check(1200, false, 6);
        }
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Theory]
    [InlineData(22050)]
    [InlineData(48000)]
    [InlineData(192000)]
    public void ShorterRNNoiseTrackMatchesFreshRenderWithoutDiscardingTheLongerVersion(int rate)
    {
        var noise = BuiltInEffects.Create(EffectKind.RNNoise);
        var package = EffectPackages.Apply(new(Guid.NewGuid(), "Voice", "", [noise, new(EffectKind.Echo, 10)]));
        var project = Chain(TestProjects.Create(7111) with { SampleRate = rate }, true, package);
        var longer = Extend(project, 12433);
        var shorter = Extend(project, 7128);
        using var buffer = TestProjects.Buffer(7111, sampleRate: rate);
        using var cache = new PluginRenderCache(new GainRenderer());
        using var fresh = new PluginRenderCache(new GainRenderer());
        using var first = cache.Prepare(longer, _ => buffer);
        Assert.True(cache.CanReuse(project.Tracks[0], null, rate, shorter.Duration, _ => buffer));
        using var trimmed = cache.Prepare(shorter, _ => buffer);
        using var reference = fresh.Prepare(shorter, _ => buffer);
        Assert.Equal(shorter.Duration, trimmed.Duration);
        Assert.Equal(Render(reference, 12433), Render(trimmed, 12433));
        Assert.True(cache.CanReuse(project.Tracks[0], null, rate, longer.Duration, _ => buffer));
        Assert.False(cache.CanReuse(project.Tracks[0], null, rate, longer.Duration + 1, _ => buffer));

        foreach (var next in new[] { noise, Plugin(), BuiltInEffects.Create(EffectKind.Normalizer) })
        {
            var unsafeChain = Chain(project, true, noise, next);
            using var baked = cache.Prepare(Extend(unsafeChain, 12433), _ => buffer);
            Assert.False(cache.CanReuse(unsafeChain.Tracks[0], null, rate, shorter.Duration, _ => buffer));
        }
    }

    [Fact]
    public void TrackNormalizationReusesOnlyCompleteTailsAcrossProjectEnds()
    {
        using var backend = new FakeBackend();
        using var temp = new TempDirectory();
        using var engine = new AudioEngine(backend, null, new AudioLibrary(backend, new(temp.Path, 0)));
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer());
        var project = Chain(TestProjects.Create(), true, new(EffectKind.Echo, 10, Mix: 1, Feedback: 0),
            new(EffectKind.Normalizer, .8f));
        foreach (var (duration, scans) in new[] { (100, 1), (490, 1), (900, 0), (490, 0), (489, 1) })
        {
            var next = Extend(project, duration);
            Assert.Equal(scans != 0, engine.NeedsWorker(next));
            var plan = engine.Prepare(next);
            Assert.Equal(scans, plan.NormalizationAnalysisCount);
            if (duration >= 490) Assert.Equal(.8f, Render(plan, 490)[^2]);
            engine.Publish(plan, false);
        }
    }

    private static float[] Render(RenderPlan plan, int frames, long at = 0)
    {
        var output = new float[frames * 2];
        plan.Render(at, output);
        return output;
    }
    private static PluginDescription Registration(string path, string id = "test-gain") => new()
    {
        Path = path,
        ClassId = id,
        Name = "Test Gain",
        Vendor = "Tests",
        Format = PluginFormat.Vst3,
        Category = "Effect",
        InputChannels = 2,
        OutputChannels = 2
    };

    [Fact]
    public async Task CancelledRefreshKeepsTheLiveBakeAndCanBeRetried()
    {
        using var backend = new FakeBackend();
        using var cancel = new CancellationTokenSource();
        var renderer = new GainRenderer();
        using var engine = new AudioEngine(backend, new PluginRenderCache(renderer));
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(100));
        var project = Chain(TestProjects.Create(100), false, Plugin());
        engine.Publish(engine.Prepare(project), false);
        engine.Transport.Play();
        backend.Output!.Pull(3);

        renderer.BeforeProcessing = cancel.Cancel;
        var changed = Chain(project, false, Plugin(3));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.RefreshPluginsAsync(changed, cancel.Token));
        Assert.Null(engine.State.PreparationError);
        Assert.True(engine.Transport.IsPlaying);
        Assert.Equal(3, engine.Transport.Position);
        Assert.All(backend.Output.Pull(2), sample => Assert.Equal(.5f, sample));

        renderer.BeforeProcessing = null;
        await engine.RefreshPluginsAsync(changed, CancellationToken.None);
        Assert.All(backend.Output.Pull(2), sample => Assert.Equal(.75f, sample));
    }

    [Fact]
    public void PluginBudgetCountsEachUncachedPassAndSkipsReusedBakes()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend, new PluginRenderCache(new GainRenderer()),
            new AudioLibrary(backend, new(temp.Path, 200 * 8)));
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(100));
        var project = Chain(TestProjects.Create(100), false, Plugin());
        Assert.False(engine.NeedsWorker(project));
        var both = project with { Tracks = [project.Tracks[0] with { Effects = [Plugin()] }] };
        Assert.True(engine.NeedsWorker(both));
        engine.Publish(engine.Prepare(project), false);
        Assert.False(engine.NeedsWorker(both));
    }

    [AvaloniaTheory]
    [InlineData("cancel")]
    [InlineData("failure")]
    [InlineData("commit")]
    public async Task PendingTrackEditShowsNewClipPositionBeforePublication(string outcome)
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new GainRenderer();
        var session = new ProjectSession();
        var library = new AudioLibrary(backend, new(temp.Path, 8));
        using var vm = new MainViewModel(session, library, new AudioTransport(backend), backend,
            new JsonProjectStore(), temp.Path, pluginRenderer: renderer);
        library.Add(TestProjects.AssetId, TestProjects.Buffer());
        var original = Chain(TestProjects.Create(), true, Plugin());
        session.Open(original);
        var track = original.Tracks[0];
        var clip = track.Clips[0];
        vm.Select(track.Id, clip.Id);
        var inspected = false;
        renderer.Fail = outcome == "failure";
        renderer.BeforeProcessing = () => Dispatcher.UIThread.Invoke(() =>
        {
            Assert.True(vm.IsBusy);
            Assert.False(vm.CanEdit);
            Assert.Same(original, vm.Project);
            Assert.False(session.CanUndo);
            Assert.False(vm.IsDirty);
            Assert.Equal(48000, vm.SelectedClip!.Start);
            Assert.Equal("1", vm.Inspector.Properties.StartText);
            Assert.Contains("Move clips", vm.StatusBarText);
            Assert.Contains("Esc to cancel", vm.StatusBarText);
            vm.Delete();
            if (outcome == "cancel") vm.CancelOperation();
            inspected = true;
        });
        vm.Move(clip.Id, track.Id, 48000);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (vm.IsBusy) await Task.Delay(5, timeout.Token);
        Assert.True(inspected, vm.Status);
        Assert.True(vm.CanEdit);
        Assert.False(vm.ShowJobProgress);
        Assert.Equal(outcome == "commit", session.CanUndo);
        Assert.Equal(outcome == "commit" ? 48000 : 0, vm.SelectedClip!.Start);
        Assert.Same(vm.Project.Tracks[0].Clips[0], vm.SelectedClip);
        if (outcome == "failure") Assert.Contains("Test plugin failed", vm.StatusBarText);
        if (outcome == "cancel") Assert.Contains("Cancelled", vm.StatusBarText);
    }

    [AvaloniaFact]
    public async Task PendingEffectOrderFollowsUndoRedoAndRollsBackOnCancellation()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new GainRenderer();
        var session = new ProjectSession();
        var library = new AudioLibrary(backend, new(temp.Path, 8));
        using var vm = new MainViewModel(session, library, new AudioTransport(backend), backend,
            new JsonProjectStore(), temp.Path, pluginRenderer: renderer);
        library.Add(TestProjects.AssetId, TestProjects.Buffer());
        var original = Chain(TestProjects.Create(), true, Plugin(), BuiltInEffects.Create(EffectKind.Gain));
        session.Open(original);
        vm.Select(original.Tracks[0].Id, null);
        var plugin = vm.Inspector.Effects[0];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        async Task Check(Action action, int index, string message, bool cancel = false)
        {
            var before = vm.Project;
            var inspected = false;
            renderer.BeforeProcessing = () => Dispatcher.UIThread.Invoke(() =>
            {
                Assert.Same(before, vm.Project);
                Assert.Same(plugin, vm.Inspector.Effects[index]);
                Assert.Contains(message, vm.StatusBarText);
                if (cancel) vm.CancelOperation();
                inspected = true;
            });
            action();
            while (vm.IsBusy) await Task.Delay(5, timeout.Token);
            Assert.True(inspected, vm.Status);
            Assert.Same(plugin, vm.Inspector.Effects[cancel ? 1 - index : index]);
        }

        await Check(() => plugin.MoveTo(1), 1, "Reorder effects", cancel: true);
        Assert.False(vm.CanUndo);
        await Check(() => plugin.MoveTo(1), 1, "Reorder effects");
        await Check(vm.Undo, 0, "undo");
        Assert.Same(original, vm.Project);
        await Check(vm.Redo, 1, "redo");
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegistryChangesCoalesceUnlessTheUserCancelsRefresh(bool cancel)
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new GainRenderer();
        var session = new ProjectSession();
        var library = new AudioLibrary(backend, new(temp.Path, 8));
        using var vm = new MainViewModel(session, library, new AudioTransport(backend), backend,
            new JsonProjectStore(), temp.Path, pluginRenderer: renderer);
        library.Add(TestProjects.AssetId, TestProjects.Buffer());
        session.Open(Chain(TestProjects.Create(), false, Plugin()));
        renderer.BeforeProcessing = () => Dispatcher.UIThread.Invoke(() =>
        {
            renderer.BeforeProcessing = null;
            vm.Plugins.Merge([]);
            vm.Plugins.Merge([]);
            if (cancel) vm.CancelOperation();
        });

        vm.Plugins.Merge([]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (vm.IsBusy) await Task.Delay(5, timeout.Token);
        Assert.True(vm.CanPlay);
        Assert.Equal(cancel ? 2 : 3, renderer.Calls);
        if (cancel)
        {
            Assert.Equal("Cancelled.", vm.Status);
            vm.RefreshPlugins();
            while (vm.IsBusy) await Task.Delay(5, timeout.Token);
        }
        Assert.Equal("Plugins refreshed.", vm.Status);
        Assert.Equal(3, renderer.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DiskBakeIgnoresMetadataAndPostBakeBalanceButInvalidatesChangedInputs(bool track)
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new GainRenderer();
        using var engine = new AudioEngine(backend, new PluginRenderCache(renderer), new AudioLibrary(backend, new(temp.Path, 0)));
        using var spool = engine.Media.Storage.Create(new(48000, 2));
        spool.Append(Enumerable.Repeat(0.125f, 8000).ToArray());
        engine.Media.Add(TestProjects.AssetId, spool.Complete());
        var project = Chain(TestProjects.Create(4000), track, Plugin());
        engine.Publish(engine.Prepare(project), false);
        var row = project.Tracks[0];
        var clip = row.Clips[0] with { Name = "Changed", Locked = true };
        var edited = project with
        {
            Tracks = [row with
            {
                Name = "Renamed",
                Pan = track ? 0.5f : 0,
                Clips = [track ? clip : clip with { Start = 34, Pan = 0.5f }]
            }]
        };
        Assert.False(engine.NeedsWorker(edited));
        using var reused = engine.Prepare(edited);
        Assert.Equal(1, renderer.Calls);
        Assert.Equal(new[] { 0.125f, 0.25f }, Render(reused, 1, 34));
        var changed = project with { Tracks = [row with { Clips = [clip with { Volume = 0.5f }] }] };
        Assert.True(engine.NeedsWorker(changed));
        using var updated = engine.Prepare(changed);
        Assert.Equal(2, renderer.Calls);
        Assert.All(Render(updated, 2), value => Assert.Equal(0.125f, value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "AudioAllocation")]
    public void OrderedChainsCachePreparedAudioWithoutModifyingSourcesAndSeekDeterministically(bool track)
    {
        var renderer = new GainRenderer();
        var cache = new PluginRenderCache(renderer);
        var source = TestProjects.Buffer(100, 0.4f);
        var project = Chain(TestProjects.Create(100), track, Plugin(), new EffectSpec(EffectKind.HardLimiter, 0.5f));
        var plan = cache.Prepare(project, _ => source);
        Assert.All(Render(plan, 100), s => Assert.Equal(0.5f, s));
        Assert.All(Render(plan, 7, 10), s => Assert.Equal(0.5f, s));
        Assert.Equal(1, renderer.Calls);
        cache.Prepare(project, _ => source);
        Assert.Equal(1, renderer.Calls);
        var reversed = Chain(project, track, new EffectSpec(EffectKind.HardLimiter, 0.5f), Plugin());
        Assert.All(Render(cache.Prepare(reversed, _ => source), 100), s => Assert.Equal(0.8f, s));
        Assert.Equal(0.4f, source.Sample(0, 0));
        Assert.Equal(EffectKind.Plugin, (track ? project.Tracks[0].Effects : project.Tracks[0].Clips[0].Effects)[0].Kind);
        var scratch = new float[128];
        plan.Render(0, scratch);
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        plan.Render(0, scratch);
        Assert.Equal(bytes, GC.GetAllocatedBytesForCurrentThread());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NormalizerAnalyzesPluginOutputAndBypassSkipsNativePreparation(bool track)
    {
        var renderer = new GainRenderer();
        var cache = new PluginRenderCache(renderer);
        var source = TestProjects.Buffer(20);
        var project = Chain(TestProjects.Create(20), track, Plugin(3), new EffectSpec(EffectKind.Normalizer, 0.6f));
        Assert.All(Render(cache.Prepare(project, _ => source), 20), s => Assert.Equal(0.6f, s, 5));
        project = Chain(project, track, Plugin(3) with { Bypassed = true });
        Assert.All(Render(cache.Prepare(project, _ => source), 20), s => Assert.Equal(0.25f, s));
        Assert.Equal(1, renderer.Calls);
    }

    [Fact]
    public void ClipVolumePanAndTrackVolumeAreAppliedExactlyOnceBeforeTheCorrectChain()
    {
        var renderer = new GainRenderer();
        var project = Chain(TestProjects.Create(20, 10), false, Plugin(2));
        var clip = project.Tracks[0].Clips[0] with { Volume = 0.5f, Pan = 0.5f };
        project = project with { Tracks = [project.Tracks[0] with { Clips = [clip], Volume = 2, Pan = -0.5f, Effects = [Plugin(0.5f)] }] };
        var plan = new PluginRenderCache(renderer).Prepare(project, _ => TestProjects.Buffer(20, 0.4f));
        var audio = Render(plan, 40);
        Assert.All(audio.Take(20), s => Assert.Equal(0, s));
        Assert.All(audio.Skip(20).Take(40), s => Assert.Equal(0.2f, s, 6));
        Assert.All(audio.Skip(60), s => Assert.Equal(0, s));
        Assert.Equal(30, plan.Duration);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MonoCentersBeforeClipEffectsAndAfterTrackEffectsWithoutPrematureAveraging(bool trackPlugin)
    {
        var renderer = new GainRenderer { LeftOnly = true };
        var project = Chain(TestProjects.Create(20), false, Plugin(4));
        project = project with
        {
            Tracks = [project.Tracks[0] with
            {
                Layout = TrackChannelLayout.Mono,
                Effects = trackPlugin ? [Plugin(1)] : [new EffectSpec(EffectKind.HardLimiter, 0.3f)]
            }]
        };
        var plan = new PluginRenderCache(renderer).Prepare(project, _ => TestProjects.Buffer(20, 0.2f));
        Assert.All(Render(plan, 20), s => Assert.Equal(trackPlugin ? 0.4f : 0.15f, s, 6));
    }

    [Fact]
    public void PreparedTrackInputIsNotClippedBeforePlugins()
    {
        var project = Chain(TestProjects.Create(20), true, Plugin(0.1f));
        project = project with { Tracks = [project.Tracks[0] with { Volume = 8 }] };
        var plan = new PluginRenderCache(new GainRenderer()).Prepare(project, _ => TestProjects.Buffer(20, 0.5f));
        Assert.All(Render(plan, 20), s => Assert.Equal(0.4f, s, 6));
    }

    [Fact]
    public void PluginsCanBeInsertedBeforeImportingAudioIntoAnEmptyTrack()
    {
        var renderer = new GainRenderer();
        var cache = new PluginRenderCache(renderer);
        var empty = new AudioProject { Tracks = [new AudioTrack { Effects = [Plugin()] }] };
        var plan = cache.Prepare(empty, _ => throw new InvalidOperationException("No source expected"));
        Assert.Equal(0, plan.Duration);
        Assert.Equal(0, renderer.Calls);
        Assert.All(Render(plan, 20), s => Assert.Equal(0, s));
        var imported = TestProjects.Create(20);
        imported = imported with { Tracks = [empty.Tracks[0] with { Clips = imported.Tracks[0].Clips }] };
        Assert.All(Render(cache.Prepare(imported, _ => TestProjects.Buffer(20)), 20), s => Assert.Equal(0.5f, s));
        Assert.Equal(1, renderer.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PluginChainsPreserveClipEdgeAndProjectEndTailBounds(bool track)
    {
        var project = TestProjects.Create(200) with { SampleRate = 8000 };
        var first = project.Tracks[0].Clips[0] with { Length = 40 };
        var anchor = first with { Id = Guid.NewGuid(), Muted = true, Start = 160 };
        var effects = ImmutableArray.Create(Plugin(1), new EffectSpec(EffectKind.Echo, 10, Mix: 1, Feedback: 0));
        project = project with
        {
            Tracks = [project.Tracks[0] with
            {
                Effects = track ? effects : [],
                Clips = [first with { Effects = track ? [] : effects }, anchor]
            }]
        };
        var plan = new PluginRenderCache(new GainRenderer()).Prepare(project, _ => TestProjects.Buffer(200, sampleRate: 8000));
        var output = Render(plan, 240);
        for (var frame = 0; frame < 240; frame++)
            Assert.Equal(track && frame is >= 80 and < 120 ? 0.25f : 0, output[frame * 2]);
        Assert.Equal(200, plan.Duration);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlaybackExportSaveOpenAndSampleRateHistorySharePluginAudio(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend
        {
            DecodeAudio = (_, format) => new DecodedAudio(format, Enumerable.Repeat(0.25f, format.SampleRate / 100 * 2).ToArray())
        };
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend),
            backend, new JsonProjectStore(), Path.Combine(directory.Path, "workspace"), pluginRenderer: new GainRenderer());
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path, 480));
        vm.Select(vm.Project.Tracks[0].Id, track ? null : vm.Project.Tracks[0].Clips[0].Id);
        vm.Edit("Plugin chain", p => Chain(p, track, Plugin(2)));
        vm.StartPlayback();
        Assert.All(backend.Output!.Pull(100), s => Assert.Equal(0.5f, s));
        var wave = Path.Combine(directory.Path, "plugins.wav");
        await vm.ExportAsync(wave);
        var bytes = File.ReadAllBytes(wave);
        for (var i = 44; i < bytes.Length; i += 2)
            Assert.InRange(Math.Abs(BitConverter.ToInt16(bytes, i) / 32768f - 0.5f), 0, 0.00004);
        await vm.ChangeSampleRateAsync(24000);
        Assert.Equal(24000, vm.Project.SampleRate);
        Assert.Equal(240, vm.Project.Duration);
        vm.Undo(); Assert.Equal(48000, vm.Project.SampleRate);
        vm.Redo(); Assert.Equal(24000, vm.Project.SampleRate);
        var path = Path.Combine(directory.Path, "plugins.audionest");
        await vm.SaveAsync(path);
        vm.New();
        await vm.OpenAsync(path);
        Assert.Equal(24000, vm.Project.SampleRate);
        vm.StartPlayback();
        Assert.All(backend.Output!.Pull(100), s => Assert.Equal(0.5f, s));
        Assert.Equal(Plugin().Plugin, (track ? vm.Project.Tracks[0].Effects : vm.Project.Tracks[0].Clips[0].Effects).Single().Plugin);
    }

    [Fact]
    public void MissingPluginsPassThroughWithoutLosingTheirStateOrChainPosition()
    {
        using var directory = new TempDirectory();
        var registry = new PluginRegistry(directory.Path);
        var spec = Plugin();
        var project = Chain(TestProjects.Create(20), false, spec, new EffectSpec(EffectKind.Gain, 2));
        var plan = new PluginRenderCache(new PluginAudioRenderer(registry)).Prepare(project, _ => TestProjects.Buffer(20));
        Assert.All(Render(plan, 20), s => Assert.Equal(0.5f, s));
        Assert.Same(spec, project.Tracks[0].Clips[0].Effects[0]);
        Assert.Contains("Not registered", registry.Status(spec.Plugin!));
    }

    [Fact]
    public void RegistryDeduplicatesPreservesDisableAndDoesNotDeleteInstalledFiles()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "gain.vst3");
        File.WriteAllText(path, "registration only");
        var registry = new PluginRegistry(directory.Path);
        registry.Merge([Registration(path), Registration(path)]);
        Assert.Single(registry.EnabledEffects);
        registry.SetEnabled(registry.Entries[0], false);
        registry.Merge([Registration(path)]);
        registry = new PluginRegistry(directory.Path);
        Assert.Null(registry.LoadError);
        Assert.Single(registry.Entries);
        Assert.Empty(registry.EnabledEffects);
        registry.Merge([new PluginDescription { Path = path, Status = PluginStatus.Failed, Error = "Crash" }]);
        Assert.Equal("test-gain", registry.Entries.Single().Description.ClassId);
        Assert.Contains("Scanner detail: Crash", registry.Entries[0].Status);
        registry.Merge([Registration(path)]);
        Assert.False(registry.Entries.Single().Enabled);
        registry.SetEnabled(registry.Entries[0], true);
        Assert.Single(registry.EnabledEffects);
        registry.Remove(registry.Entries[0]);
        Assert.True(File.Exists(path));
        Assert.Empty(new PluginRegistry(directory.Path).Entries);
    }

    [Fact]
    public void RegistryRejectsInstrumentsAndUnsupportedLayoutsFromEffectsMenu()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "suite.vst3");
        File.WriteAllText(path, "");
        var synth = Registration(path, "synth"); synth.Category = "Instrument";
        var surround = Registration(path, "surround"); surround.OutputChannels = 6;
        var registry = new PluginRegistry(directory.Path);
        registry.Merge([synth, surround]);
        Assert.Equal(2, registry.Entries.Count);
        Assert.Empty(registry.EnabledEffects);
        registry.SetEnabled(registry.Entries[0], true);
        Assert.Empty(registry.EnabledEffects);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StateEditsReorderingAndFailedPreparationAreAtomicAndUndoable(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 1024 };
        var renderer = new GainRenderer();
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend),
            backend, new JsonProjectStore(), Path.Combine(directory.Path, "workspace"), pluginRenderer: renderer);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        vm.Select(vm.Project.Tracks[0].Id, track ? null : vm.Project.Tracks[0].Clips[0].Id);
        vm.Edit("Add test plugin", p => Chain(p, track, Plugin(1), new EffectSpec(EffectKind.HardLimiter, 0.2f)));
        var editor = Assert.IsType<PluginEffectEditorViewModel>(vm.Inspector.Effects[0]);
        Assert.Empty(editor.Parameters);
        editor.IsExpanded = false;
        var original = vm.Project;
        var spec = (track ? vm.SelectedTrack!.Effects : vm.SelectedClip!.Effects)[0];
        editor.ApplyState(spec, Plugin(2).Plugin!.State);
        Assert.NotSame(original, vm.Project);
        vm.Undo(); Assert.Same(original, vm.Project);
        vm.Redo(); Assert.Equal(Plugin(2).Plugin!.State, editor.Plugin.State);
        vm.StartPlayback();
        var opens = backend.OutputOpens;
        var stops = backend.Output!.Stops;
        editor.MoveTo(1);
        Assert.Same(editor, vm.Inspector.Effects[1]);
        Assert.False(editor.IsExpanded);
        Assert.True(vm.CanPause);
        Assert.Equal(opens, backend.OutputOpens);
        Assert.Equal(stops, backend.Output.Stops);
        var before = vm.Project;
        renderer.Fail = true;
        var current = (track ? vm.SelectedTrack!.Effects : vm.SelectedClip!.Effects)[1];
        editor.ApplyState(current, Plugin(3).Plugin!.State);
        Assert.Same(before, vm.Project);
        Assert.StartsWith("Error:", vm.Status);
        vm.Undo(); // preparation also fails before history is moved
        Assert.Same(before, vm.Project);
        renderer.Fail = false;
        vm.Undo();
        Assert.Same(editor, vm.Inspector.Effects[0]);
    }

    [Fact]
    public async Task PluginSnapshotsRoundTripAndVersionSixMigrates()
    {
        using var directory = new TempDirectory();
        var project = Chain(TestProjects.Create(20), false, Plugin());
        project = project with { Assets = [project.Assets[0] with { Path = TestProjects.WriteWave(directory.Path, 20) }] };
        var path = Path.Combine(directory.Path, "plugins.audionest");
        var store = new JsonProjectStore();
        await store.SaveAsync(project, path);
        var restored = await store.LoadAsync(path);
        Assert.Equal(project.Tracks[0].Clips[0].Effects.ToArray(), restored.Tracks[0].Clips[0].Effects.ToArray());
        Assert.DoesNotContain("registration only", File.ReadAllText(path));
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json["version"] = 6;
        json["tracks"]![0]!["clips"]![0]!["effects"] = new JsonArray();
        File.WriteAllText(path, json.ToJsonString());
        Assert.Equal(AudioProject.CurrentVersion, (await store.LoadAsync(path)).Version);
        Assert.Throws<InvalidDataException>(() => Chain(project, false, Plugin() with { Plugin = Plugin().Plugin! with { State = "invalid base64!" } }).Validate());
    }

    [Fact]
    public async Task OpeningAValidProjectRecoversFromFailedRegistryRepreparation()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new GainRenderer();
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend),
            backend, new JsonProjectStore(), Path.Combine(directory.Path, "workspace"), pluginRenderer: renderer);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        var path = Path.Combine(directory.Path, "clean.audionest");
        await vm.SaveAsync(path);
        vm.Edit("Plugin", p => Chain(p, false, Plugin()));
        renderer.Fail = true;
        vm.Plugins.Merge([]);
        Assert.False(vm.CanPlay);
        Assert.Contains("Test plugin failed", vm.Status);
        await vm.OpenAsync(path);
        Assert.True(vm.CanPlay);
        vm.StartPlayback();
        Assert.True(vm.CanPause);
    }

    [AvaloniaFact]
    public async Task PluginsSubmenuAndInspectorReflectRegistrationAndTargetState()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        var registry = new PluginRegistry(Path.Combine(directory.Path, "registry"));
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend),
            backend, new JsonProjectStore(), Path.Combine(directory.Path, "workspace"), registry, new GainRenderer());
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        vm.Select(vm.Project.Tracks[0].Id, vm.Project.Tracks[0].Clips[0].Id);
        vm.Edit("Add missing plugin", p => Chain(p, false, Plugin()));
        var window = new MainWindow(vm);
        window.Show();
        void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        Layout();
        var effects = window.FindControl<Menu>("EditorMenuBar")!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Effects"));
        var submenu = Assert.IsType<MenuItem>(effects.Items[0]);
        Assert.Equal("Plugins", submenu.Header);
        Assert.IsType<Separator>(effects.Items[1]);
        Assert.False(Assert.IsType<MenuItem>(submenu.Items[0]).IsEnabled);
        var editor = Assert.IsType<PluginEffectEditorViewModel>(vm.Inspector.Effects.Single());
        Assert.False(editor.OpenInterface.CanExecute(null));
        var file = Path.Combine(directory.Path, "gain.vst3"); File.WriteAllText(file, "");
        registry.Merge([Registration(file)]);
        Layout();
        var add = Assert.IsType<MenuItem>(submenu.Items[0]);
        Assert.True(add.Command!.CanExecute(null));
        Assert.True(editor.OpenInterface.CanExecute(null));
        Assert.Single(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Open plugin interface…"));
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts");
        Directory.CreateDirectory(artifacts);
        using (var frame = window.CaptureRenderedFrame()) frame!.Save(Path.Combine(artifacts, "plugin-inspector.png"), PngOptions.Default);
        var manager = new PluginManagerWindow(registry);
        manager.Show(window); Layout();
        Assert.Equal(new[] { "Add files…", "Add folder / bundle…", "Scan standard folders", "Rescan registered" },
            manager.GetVisualDescendants().OfType<WrapPanel>().Single(p => p.Name == "PluginScanActions")
                .Children.OfType<Button>().Select(b => b.Content?.ToString()).ToArray());
        manager.GetVisualDescendants().OfType<ListBox>().Single().SelectedIndex = 0; Layout();
        using (var frame = manager.CaptureRenderedFrame()) frame!.Save(Path.Combine(artifacts, "plugin-manager.png"), PngOptions.Default);
        manager.Close(); Layout();
        vm.ClearSelection();
        Assert.False(add.Command.CanExecute(null));
        registry.SetEnabled(registry.Entries[0], false);
        Layout();
        Assert.Equal("No enabled plugins", Assert.IsType<MenuItem>(submenu.Items[0]).Header);
        vm.Select(vm.Project.Tracks[0].Id, vm.Project.Tracks[0].Clips[0].Id);
        Assert.Contains("Disabled", editor.PluginStatus);
        vm.New(); window.Close(); Layout();
    }
}
