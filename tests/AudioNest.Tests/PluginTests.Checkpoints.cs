using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Persistence;
using AudioNest.Plugins;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

namespace AudioNest.Tests;

public sealed partial class PluginTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void CheckpointsResumeOnlyTheUnchangedActivePrefix(bool track, bool disk)
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, disk ? 0 : 1 << 20);
        using var source = TestProjects.Buffer(17001, .03f);
        using var replacement = TestProjects.Buffer(17001, .05f);
        var renderer = new GainRenderer();
        using var root = new PluginRenderCache(renderer);
        using var cache = root.Fork(storage);
        var project = TestProjects.Create(17001);
        var first = Plugin(2);
        var second = Plugin(3);
        var package = EffectPackages.Apply(new(Guid.NewGuid(), "Test", "", [first, second]));

        void Check(AudioProject next, AudioBuffer input, int calls)
        {
            var before = renderer.Calls;
            using var plan = cache.Prepare(next, _ => input);
            Assert.Equal(calls, renderer.Calls - before);
            using var fresh = new PluginRenderCache(new GainRenderer());
            using var reference = fresh.Prepare(next, _ => input);
            Assert.Equal(Render(reference, 17001), Render(plan, 17001));
        }

        Check(Chain(project, track, package, Plugin(4)), source, 3);
        Assert.Equal(2, storage.Checkpoints.Count);
        Assert.Equal(disk, storage.Checkpoints.DiskBytes > 0);
        Assert.Equal(!disk, storage.Checkpoints.RamBytes > 0);
        Check(Chain(project, track, first, second, Plugin(4)), source, 0);
        Check(Chain(project, track, first, second, Plugin(5)), source, 1);
        Check(Chain(project, track, first, second), source, 0);
        Check(Chain(project, track, first, second, Plugin(6)), source, 1);
        Check(Chain(project, track, first, Plugin(6), second), source, 2);
        Check(Chain(project, track, first, Plugin(6) with { Bypassed = true }, second), source, 1);
        Check(Chain(project, track, first, second, Plugin(4)), replacement, 3);
        var row = project.Tracks[0];
        var changed = project with { Tracks = [row with { Clips = [row.Clips[0] with { Volume = .4f }] }] };
        Check(Chain(changed, track, first, second, Plugin(7)), replacement, 3);
        Assert.True(storage.Checkpoints.Hits >= 5);
        cache.Dispose();
        Assert.Equal(0, storage.Checkpoints.Count);
        Assert.Equal(0, storage.ResidentBytes);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public void CheckpointForkSurvivesRetirementAndDoesNotPublishFailedWork()
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, 0);
        using var buffer = TestProjects.Buffer();
        var renderer = new GainRenderer();
        using var root = new PluginRenderCache(renderer);
        using var original = root.Fork(storage);
        var project = Chain(TestProjects.Create(), true, Plugin(), Plugin(3), Plugin(4));
        using (original.Prepare(project, _ => buffer)) { }
        using var fork = original.Fork(storage);
        original.Dispose();
        Assert.Equal(2, storage.Checkpoints.Count);
        var changed = Chain(project, true, Plugin(), Plugin(5), Plugin(6));
        renderer.BeforeProcessing = () => renderer.Fail = renderer.Calls == 5;
        Assert.Throws<InvalidDataException>(() => fork.Prepare(changed, _ => buffer));
        Assert.Equal(2, storage.Checkpoints.Count);
        Assert.Equal(3, Directory.GetFiles(temp.Path).Length);
        renderer.BeforeProcessing = null;
        renderer.Fail = false;
        using var plan = fork.Prepare(Chain(project, true, Plugin(), Plugin(3), Plugin(7)), _ => buffer);
        Assert.Equal(6, renderer.Calls);
        fork.Dispose();
        Assert.Equal(0, storage.Checkpoints.Count);
        Assert.Single(Directory.GetFiles(temp.Path));
        Assert.All(Render(plan, 10), x => Assert.Equal(1, x));
    }

    [Fact]
    public void CheckpointsRespectChainMemoryAndConfiguredDiskLimits()
    {
        using var temp = new TempDirectory();
        using var source = TestProjects.Buffer();
        var project = Chain(TestProjects.Create(), true, Enumerable.Repeat(Plugin(1), 12).ToArray());
        using var root = new PluginRenderCache(new GainRenderer());
        void Check(AudioStorage storage, int expected)
        {
            using (var cache = root.Fork(storage))
            using (var plan = cache.Prepare(project, _ => source))
            {
                Assert.Equal(expected, storage.Checkpoints.Count);
                Assert.All(Render(plan, 10), x => Assert.Equal(.25f, x));
            }
            Assert.Equal(0, storage.Checkpoints.Count);
            Assert.Equal(0, storage.ResidentBytes);
        }

        Check(new AudioStorage(temp.Path), 4);
        // One spool chunk and enough room for final PCM only.
        Check(new AudioStorage(temp.Path, memoryBudget: 65536 + 80), 0);
        var settings = new AudioCache(Path.Combine(temp.Path, "decoded"), Path.Combine(temp.Path, "limit"));
        settings.SetLimit(1024);
        Check(new AudioStorage(temp.Path, 0, cache: settings), 0);
    }

    [Fact]
    public async Task ReprocessingRescansBuiltInsAndRejectsLiveDelayState()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(1000));
        var project = Chain(TestProjects.Create(1000), true, new(EffectKind.Echo, 10, Mix: 1, Feedback: 0),
            new(EffectKind.Normalizer, .8f));
        var first = engine.Prepare(project);
        engine.Publish(first, false);
        using var ordinary = await engine.PrepareAsync(project);
        Assert.Equal(0, ordinary.NormalizationAnalysisCount);
        using var rebuilt = await engine.PrepareAsync(project, mode: AudioPreparation.Reprocess);
        Assert.Equal(1, rebuilt.NormalizationAnalysisCount);
        Render(first, 480);
        rebuilt.AdoptStateFrom(first);
        Assert.Equal(0, Render(rebuilt, 1, 480)[0]);
        ordinary.AdoptStateFrom(first);
        Assert.Equal(.8f, Render(ordinary, 1, 480)[0]);
    }

    [Fact]
    public void DisabledDiskCacheAndTransientJobsSkipOptionalWrites()
    {
        using var temp = new TempDirectory();
        var settings = new AudioCache(Path.Combine(temp.Path, "cache"), Path.Combine(temp.Path, "limit"));
        settings.SetLimit(0);
        var storage = new AudioStorage(temp.Path, 0, cache: settings);
        using var buffer = TestProjects.Buffer();
        using var root = new PluginRenderCache(new GainRenderer());
        using var cache = root.Fork(storage);
        var project = Chain(TestProjects.Create(), false, Plugin(), Plugin(3));
        using var plan = cache.Prepare(project, _ => buffer);
        Assert.Equal(0, storage.Checkpoints.Count);
        settings.SetLimit(AudioCache.DefaultLimit);
        using var preview = root.Fork(storage, AudioPreparation.Transient);
        using var transient = preview.Prepare(project, _ => buffer);
        Assert.Equal(0, storage.Checkpoints.Count);
        Assert.Equal(Render(plan, 10), Render(transient, 10));
    }

    [AvaloniaFact]
    public async Task ReprocessTimelineBypassesBothChainsWithoutAnEditAndRollsBackOnErrorOrEscape()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new GainRenderer();
        var session = new ProjectSession();
        var library = new AudioLibrary(backend, new(temp.Path, 0));
        using var vm = new MainViewModel(session, library, new AudioTransport(backend), backend,
            new JsonProjectStore(), temp.Path, pluginRenderer: renderer);
        library.Add(TestProjects.AssetId, TestProjects.Buffer(100));
        var project = Chain(TestProjects.Create(100), false, Plugin(), Plugin());
        project = project with { Tracks = [project.Tracks[0] with { Effects = [Plugin(), Plugin()] }] };
        session.Open(project);
        vm.Seek(37);
        Assert.Equal(4, renderer.Calls);
        var window = new MainWindow(vm);
        var tools = window.FindControl<Menu>("EditorMenuBar")!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Tools"));
        var command = tools.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Reprocess timeline audio")).Command!;
        Assert.True(command.CanExecute(null));
        await vm.ReprocessTimelineAsync();
        Assert.Equal("Timeline audio reprocessed.", vm.Status);
        Assert.Equal(8, renderer.Calls);
        renderer.Fail = true;
        await vm.ReprocessTimelineAsync();
        Assert.Contains("Test plugin failed", vm.Status);
        renderer.Fail = false;
        renderer.BeforeProcessing = () => Dispatcher.UIThread.Invoke(() =>
        {
            Assert.False(command.CanExecute(null));
            Assert.Contains("Reprocessing timeline audio", vm.Status);
            vm.CancelOperation();
        });
        await vm.ReprocessTimelineAsync();
        Assert.Equal("Cancelled.", vm.Status);
        Assert.Equal(37, vm.Position);
        Assert.True(vm.CanPlay);
        Assert.Same(project, vm.Project);
        Assert.False(vm.CanUndo);
        Assert.False(vm.IsDirty);
        Assert.Equal(2, library.Storage.Checkpoints.Count);
        window.Close();
    }
}
