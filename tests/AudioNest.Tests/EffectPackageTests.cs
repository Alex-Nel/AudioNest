using System.Collections.Immutable;
using System.Text.Json.Nodes;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Persistence;
using AudioNest.Plugins;
using AudioNest.Hardware;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AudioNest.Tests;

public sealed class EffectPackageTests
{
    private static EffectPackageDefinition Definition(params EffectSpec[] effects) =>
        new(Guid.NewGuid(), "Voice Cleanup", "Gentle cleanup", effects.ToImmutableArray());
    private static EffectPackageDefinition GainPackage() => Definition(new EffectSpec(EffectKind.Gain, 2),
        new EffectSpec(EffectKind.HardLimiter, 0.2f));
    private static MainViewModel Create(FakeBackend backend, TempDirectory directory) =>
        new(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend), backend,
            new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
    private static async Task Setup(MainViewModel vm, TempDirectory directory, bool track)
    {
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path, 480));
        vm.Select(vm.Project.Tracks[0].Id, track ? null : vm.Project.Tracks[0].Clips[0].Id);
        vm.Packages.Save(GainPackage());
        vm.AddEffect(EffectKind.Gain);
        vm.AddPackage(vm.Packages.Packages.Single());
    }
    private static PackageEffectEditorViewModel Package(MainViewModel vm) =>
        vm.Inspector.Effects.OfType<PackageEffectEditorViewModel>().First();
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    private static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Layout();
    }
    private static AudioProject WithChain(bool track, params EffectSpec[] effects)
    {
        var project = TestProjects.Create(2000);
        return project with
        {
            Tracks = [project.Tracks[0] with
            {
                Effects = track ? effects.ToImmutableArray() : [],
                Clips = [project.Tracks[0].Clips[0] with { Effects = track ? [] : effects.ToImmutableArray() }]
            }]
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "AudioAllocation")]
    public void DspUsesFlattenedOrderAcrossGroupBoundariesAndPackageBypassPreservesChildFlags(bool track)
    {
        var group = EffectPackages.Apply(Definition(new EffectSpec(EffectKind.Gain, 2),
            new EffectSpec(EffectKind.Gain, 8, Bypassed: true), new EffectSpec(EffectKind.HardLimiter, 0.2f)));
        var source = TestProjects.Buffer(2000, 0.4f);
        var result = new float[4000];
        var plan = new RenderPlan(WithChain(track, group, new EffectSpec(EffectKind.Gain, 2)), _ => source);
        plan.Render(0, result);
        Assert.All(result, s => Assert.Equal(0.4f, s));
        var bypassed = group with { Bypassed = true };
        new RenderPlan(WithChain(track, bypassed, new EffectSpec(EffectKind.Gain, 2)), _ => source).Render(0, result);
        Assert.All(result, s => Assert.Equal(0.8f, s));
        Assert.True(bypassed.Package!.Effects[1].Bypassed);
        Assert.False(bypassed.Package.Effects[0].Bypassed);
        var normalized = WithChain(track, new EffectSpec(EffectKind.Gain, 3),
            EffectPackages.Apply(Definition(new EffectSpec(EffectKind.Normalizer, 0.5f))), new EffectSpec(EffectKind.Gain, 0.5f));
        new RenderPlan(normalized, _ => source).Render(0, result);
        Assert.All(result, s => Assert.Equal(0.25f, s, 5));
        plan.Render(0, result);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        plan.Render(0, result);
        Assert.Equal(allocated, GC.GetAllocatedBytesForCurrentThread());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppliedCopiesStayIndependentAndLibraryChangesNeverRewriteThem(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, track);
        var first = Package(vm);
        var saved = vm.Packages.Packages.Single();
        vm.AddPackage(saved);
        var second = vm.Inspector.Effects.OfType<PackageEffectEditorViewModel>().Last();
        Assert.NotEqual(first.Package.InstanceId, second.Package.InstanceId);
        Assert.NotSame(first.Package.Effects[0], second.Package.Effects[0]);
        var project = vm.Project;
        vm.Packages.Save(saved with { Name = "Renamed", Effects = [new EffectSpec(EffectKind.Gain, 4)] });
        Assert.Same(project, vm.Project);
        Assert.Equal("Voice Cleanup", first.Name);
        Assert.Equal(2, first.Package.Effects.Length);
        ((GainEffectEditorViewModel)first.Effects[0]).Value = 3;
        Assert.Equal(2, second.Package.Effects[0].Value);
        Assert.Equal(4, vm.Packages.Find(saved.Id)!.Effects.Single().Value);
        vm.Packages.Delete(saved.Id);
        Assert.False(first.HasLibraryEntry);
        Assert.True(first.IsModified);
        first.ResetToSaved(); // embedded baseline remains usable without the library
        Assert.Equal(2, first.Package.Effects[0].Value);
        Assert.False(first.IsModified);
        Assert.Equal(2, second.Package.Effects.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChildEditsOrderingMembershipAndUngroupAreGuardedSingleUndoEdits(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, track);
        var group = Package(vm);
        Assert.False(group.IsModified);
        group.Enabled = false;
        Assert.False(group.IsModified);
        group.Enabled = true;
        var child = (GainEffectEditorViewModel)group.Effects[0];
        child.IsExpanded = false;
        child.Value = 3;
        Assert.True(group.IsModified);
        vm.Undo(); Assert.Equal(2, child.Value); Assert.False(group.IsModified);
        vm.Redo(); Assert.Equal(3, child.Value);
        var before = vm.Project;
        child.MoveTo(1);
        Assert.Same(child, group.Effects[1]);
        Assert.False(child.IsExpanded);
        Assert.Equal(1, child.Index);
        vm.Undo(); Assert.Same(before, vm.Project); Assert.Same(child, group.Effects[0]);
        group.AddEffect(EffectKind.Echo);
        Assert.Equal(3, group.Effects.Count);
        group.Effects[2].Remove.Execute(null);
        Assert.Equal(2, group.Effects.Count);
        vm.Undo(); Assert.Equal(3, group.Effects.Count);
        group.Enabled = false;
        before = vm.Project;
        group.Ungroup();
        Assert.DoesNotContain(vm.FocusedEffects, e => e.Kind == EffectKind.Package);
        Assert.All(vm.FocusedEffects.Skip(1), e => Assert.True(e.Bypassed));
        vm.Undo(); Assert.Same(before, vm.Project); Assert.Same(group, Package(vm));
        Assert.False(child.IsExpanded);
        vm.Select(vm.Project.Tracks[0].Id, track ? vm.Project.Tracks[0].Clips[0].Id : null);
        before = vm.Project;
        child.MoveTo(1); child.Value = 4; group.AddEffect(EffectKind.Gain);
        Assert.Same(before, vm.Project);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackageInsertionRemovalAndReorderKeepPlaybackRunningAndOneStepHistory(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 4800 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, track);
        var group = Package(vm);
        vm.StartPlayback();
        var output = backend.Output!;
        output.Pull(64);
        var opens = backend.OutputOpens;
        var stops = output.Stops;
        var position = vm.Position;
        var before = vm.Project;
        group.MoveTo(0);
        Assert.True(vm.CanPause);
        Assert.Equal(position, vm.Position);
        Assert.Equal(opens, backend.OutputOpens);
        Assert.Equal(stops, output.Stops);
        vm.Undo(); Assert.Same(before, vm.Project);
        group.Remove.Execute(null);
        Assert.Single(vm.Inspector.Effects);
        vm.Undo(); Assert.Same(before, vm.Project);
        vm.Undo(); Assert.Single(vm.Inspector.Effects); // undo package insertion as a unit
        vm.Redo(); Assert.Equal(2, vm.Inspector.Effects.Count);
    }

    [Fact]
    public void DefinitionsRejectNestedPackagesAndInvalidOrDuplicateAppliedIdentities()
    {
        var nested = Definition(EffectPackages.Apply(GainPackage()));
        Assert.Throws<InvalidDataException>(nested.Validate);
        var applied = EffectPackages.Apply(GainPackage());
        Assert.Throws<InvalidDataException>(() => WithChain(false, applied, applied).Validate());
        Assert.Throws<InvalidDataException>(() => WithChain(false, applied with
        {
            Package = applied.Package! with { InstanceId = Guid.Empty }
        }).Validate());
        Assert.Throws<InvalidDataException>(() => Definition(new EffectSpec(EffectKind.Gain, float.NaN)).Validate());
    }

    [Fact]
    public void LibraryImportExportDuplicateAndDeleteArePortableAndAtomic()
    {
        using var directory = new TempDirectory();
        var library = new EffectPackageLibrary(Path.Combine(directory.Path, "library"));
        var definition = GainPackage();
        library.Save(definition);
        var path = Path.Combine(directory.Path, "package.audiopack");
        library.Export(definition.Id, path);
        library.Import(path);
        Assert.Equal(2, library.Packages.Count);
        Assert.Equal(2, library.Packages.Select(p => p.Id).Distinct().Count());
        var copy = library.Duplicate(definition.Id);
        Assert.NotEqual(definition.Id, copy.Id);
        Assert.Equal(definition.Effects.ToArray(), copy.Effects.ToArray());
        Assert.Equal(3, new EffectPackageLibrary(Path.Combine(directory.Path, "library")).Packages.Count);
        var bytes = File.ReadAllBytes(path);
        File.WriteAllText(path, "{\"version\":999,\"packages\":[]}");
        Assert.Throws<InvalidDataException>(() => library.Import(path));
        Assert.Equal(3, library.Packages.Count);
        File.WriteAllBytes(path, bytes);
        library.Delete(definition.Id);
        Assert.Equal(2, library.Packages.Count);
        Assert.Single(EffectPackageLibrary.Read(path));
    }

    [Fact]
    public void LibraryHistoryIsSeparateAtomicAndDoesNotOverwriteCorruptFiles()
    {
        using var directory = new TempDirectory();
        var location = Path.Combine(directory.Path, "library");
        var library = new EffectPackageLibrary(location);
        var original = GainPackage();
        library.Save(original);
        library.Save(original with { Description = "Updated description" });
        library.Undo();
        Assert.Equal(original, library.Find(original.Id));
        library.Redo();
        Assert.Equal("Updated description", library.Find(original.Id)!.Description);
        library.Delete(original.Id);
        library.Undo();
        Assert.NotNull(library.Find(original.Id));
        Assert.Single(new EffectPackageLibrary(location).Packages);
        var path = Path.Combine(location, "effect-packages.json");
        File.WriteAllText(path, "invalid JSON");
        var unreadable = new EffectPackageLibrary(location);
        Assert.NotNull(unreadable.LoadError);
        Assert.Throws<InvalidDataException>(() => unreadable.Save(original));
        Assert.Equal("invalid JSON", File.ReadAllText(path));
    }

    [Fact]
    public void LibraryRejectsInvalidImportAndFailedSaveWithoutPublishingPartialChanges()
    {
        using var directory = new TempDirectory();
        var library = new EffectPackageLibrary(directory.Path);
        var original = GainPackage();
        library.Save(original);
        var path = Path.Combine(directory.Path, "nested.json");
        File.WriteAllText(path, "{\"version\":1,\"packages\":[{\"id\":\"" + Guid.NewGuid() +
            "\",\"name\":\"Bad\",\"description\":\"\",\"effects\":[{\"kind\":12,\"value\":0}]}]}");
        Assert.Throws<InvalidDataException>(() => library.Import(path));
        Assert.Single(library.Packages);
        var revision = library.Revision;
        var libraryPath = Path.Combine(directory.Path, "effect-packages.json");
        File.Move(libraryPath, libraryPath + ".backup");
        Directory.CreateDirectory(libraryPath);
        var failure = Record.Exception(() => library.Save(original with { Name = "Cannot publish" }));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Equal(original, library.Packages.Single());
        Assert.Equal(revision, library.Revision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPackagePreparationCannotPublishAnInsertionOrAdvanceHistory(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend
        {
            DecodeAudio = (_, format) => new DecodedAudio(format, Enumerable.Repeat(float.MaxValue, 1000).ToArray())
        };
        using var vm = Create(backend, directory);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        vm.Select(vm.Project.Tracks[0].Id, track ? null : vm.Project.Tracks[0].Clips[0].Id);
        var definition = Definition(new EffectSpec(EffectKind.Gain, 16), new EffectSpec(EffectKind.Normalizer, 0.5f));
        vm.Packages.Save(definition);
        var before = vm.Project;
        vm.AddPackage(definition);
        Assert.Same(before, vm.Project);
        Assert.StartsWith("Error:", vm.Status);
        Assert.Empty(vm.FocusedEffects);
        vm.Undo(); // undo import, not the failed insertion
        Assert.Empty(vm.Project.Tracks[0].Clips);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChildPreviewCancelledByReorderDoesNotCommitAtItsOldOrNewSlot(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, track);
        var group = Package(vm);
        var gain = (GainEffectEditorViewModel)group.Effects[0];
        var before = vm.Project;
        gain.BeginAdjustment();
        gain.Value = 4;
        Assert.Same(before, vm.Project);
        gain.MoveTo(1);
        gain.EndAdjustment();
        Assert.Equal(2, group.Package.Effects[1].Value);
        Assert.Equal(0.2f, group.Package.Effects[0].Value);
        vm.Undo();
        Assert.Same(before, vm.Project);
    }

    [Fact]
    public void GroupWrapperChangesPreserveUnchangedProcessorStateAtLiveHandoff()
    {
        var definition = Definition(new EffectSpec(EffectKind.Echo, 10, Mix: 1, Feedback: 0.5f));
        var group = EffectPackages.Apply(definition);
        var project = WithChain(false, group) with { SampleRate = 8000 };
        var source = new float[4000]; source[0] = source[1] = 0.5f;
        var buffer = new AudioBuffer(new DecodedAudio(new PcmFormat(8000, 2), source));
        var reference = new RenderPlan(project, _ => buffer);
        var expected = new float[1024]; reference.Render(0, expected);
        var original = new RenderPlan(project, _ => buffer);
        var first = new float[512]; original.Render(0, first);
        var updated = project with
        {
            Tracks = [project.Tracks[0] with
            {
                Clips = [project.Tracks[0].Clips[0] with
                {
                    Effects = [group with { Package = group.Package! with { Saved = definition with { Description = "Metadata only" } } }]
                }]
            }]
        };
        var next = new RenderPlan(updated, _ => buffer);
        next.AdoptStateFrom(original);
        var remainder = new float[512]; next.Render(256, remainder);
        Assert.Equal(expected.Take(512), first);
        Assert.Equal(expected.Skip(512), remainder);
    }

    [Fact]
    public async Task ClipboardSplitSampleRateHistoryAndExportPreserveIndependentPackages()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend
        {
            DecodeAudio = (_, format) => new DecodedAudio(format, Enumerable.Repeat(0.25f, format.SampleRate / 100 * 2).ToArray())
        };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false);
        vm.Copy(); vm.Seek(vm.Project.Duration); vm.Paste();
        var clips = vm.Project.Tracks[0].Clips;
        Assert.Equal(2, clips.Length);
        vm.Select(vm.Project.Tracks[0].Id, clips[1].Id);
        ((GainEffectEditorViewModel)Package(vm).Effects[0]).Value = 3;
        Assert.Equal(2, clips[0].Effects.Single(e => e.Package is not null).Package!.Effects[0].Value);
        vm.SplitAt(clips[1].Id, clips[1].Start + clips[1].Length / 2);
        Assert.Equal(3, vm.Project.Tracks[0].Clips.Length);
        await vm.ChangeSampleRateAsync(24000);
        Assert.Equal(24000, vm.Project.SampleRate);
        Assert.All(vm.Project.Tracks[0].Clips, c => Assert.Single(c.Effects, e => e.Package is not null));
        vm.Undo(); Assert.Equal(48000, vm.Project.SampleRate);
        vm.Redo(); Assert.Equal(24000, vm.Project.SampleRate);
        var expected = new float[vm.Project.Duration * 2];
        new RenderPlan(vm.Project, vm.Buffer).Render(0, expected);
        var path = Path.Combine(directory.Path, "packages.wav");
        await vm.ExportAsync(path);
        var bytes = File.ReadAllBytes(path);
        for (var i = 0; i < expected.Length; i++)
            Assert.InRange(Math.Abs(expected[i] - BitConverter.ToInt16(bytes, 44 + i * 2) / 32768f), 0, 0.00004);
    }

    private sealed class TestPluginRenderer : IPluginAudioRenderer
    {
        public int Calls;
        public void Process(PluginSpec specification, IPluginAudioStream audio)
        {
            Calls++;
            audio.Transform(block => { foreach (ref var sample in block) sample *= 2; });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActivePluginsInsidePackagesArePreparedAndGroupBypassSkipsTheirProcessing(bool track)
    {
        var plugin = new EffectSpec(EffectKind.Plugin, 0, Plugin: new PluginSpec(PluginTechnology.Vst3, "test", "Test plugin", ""));
        var package = EffectPackages.Apply(Definition(plugin, new EffectSpec(EffectKind.Gain, 0.5f)));
        var renderer = new TestPluginRenderer();
        var cache = new PluginRenderCache(renderer);
        var buffer = TestProjects.Buffer(2000, 0.25f);
        var output = new float[4000];
        cache.Prepare(WithChain(track, package), _ => buffer).Render(0, output);
        Assert.All(output, s => Assert.Equal(0.25f, s));
        Assert.Equal(1, renderer.Calls);
        cache.Prepare(WithChain(track, package with { Bypassed = true }), _ => buffer).Render(0, output);
        Assert.All(output, s => Assert.Equal(0.25f, s));
        Assert.Equal(1, renderer.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectsEmbedPackagesAndRoundTripWithoutAnyLibraryOrPluginInstallation(bool track)
    {
        using var directory = new TempDirectory();
        var missing = new EffectSpec(EffectKind.Plugin, 0, Plugin: new PluginSpec(PluginTechnology.Vst3, "missing",
            "Unavailable plugin", "Vendor", Convert.ToBase64String([1, 2, 3, 4])));
        var applied = EffectPackages.Apply(Definition(new EffectSpec(EffectKind.Gain, 2), missing));
        var project = WithChain(track, applied);
        project = project with { Assets = [project.Assets[0] with { Path = TestProjects.WriteWave(directory.Path, 2000) }] };
        var path = Path.Combine(directory.Path, "package.audionest");
        var store = new JsonProjectStore();
        await store.SaveAsync(project, path);
        var loaded = await store.LoadAsync(path);
        var restored = (track ? loaded.Tracks[0].Effects : loaded.Tracks[0].Clips[0].Effects).Single();
        Assert.Equal(applied.Package!.Saved.Name, restored.Package!.Saved.Name);
        Assert.Equal(applied.Package.Effects.ToArray(), restored.Package.Effects.ToArray());
        Assert.Equal(applied.Package.Saved.Effects.ToArray(), restored.Package.Saved.Effects.ToArray());
        var registry = new PluginRegistry(Path.Combine(directory.Path, "plugins"));
        var plan = new PluginRenderCache(new PluginAudioRenderer(registry)).Prepare(loaded, _ => TestProjects.Buffer(2000));
        var output = new float[4000]; plan.Render(0, output);
        Assert.All(output, s => Assert.Equal(0.5f, s));
        var library = new EffectPackageLibrary(Path.Combine(directory.Path, "library"));
        library.Save(applied.Package.Saved);
        var export = Path.Combine(directory.Path, "export.audiopack");
        library.Export(applied.Package.Saved.Id, export);
        Assert.Contains(missing.Plugin!.State, File.ReadAllText(export));
        Assert.DoesNotContain(".dll", File.ReadAllText(export));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    [InlineData(7)]
    public async Task LegacyProjectsMigrateWithoutChangingEffectOrder(int version)
    {
        using var directory = new TempDirectory();
        var project = WithChain(false, new EffectSpec(EffectKind.Gain, 2));
        project = project with { Assets = [project.Assets[0] with { Path = TestProjects.WriteWave(directory.Path, 2000) }] };
        var path = Path.Combine(directory.Path, "legacy.audionest");
        var store = new JsonProjectStore();
        await store.SaveAsync(project, path);
        var json = JsonNode.Parse(File.ReadAllText(path))!; json["version"] = version;
        File.WriteAllText(path, json.ToJsonString());
        var loaded = await store.LoadAsync(path);
        Assert.Equal(8, loaded.Version);
        Assert.Equal(project.Tracks[0].Clips[0].Effects.ToArray(), loaded.Tracks[0].Clips[0].Effects.ToArray());
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InspectorShowsNestedExistingEditorsPackageSummaryAndArrowOnlyCollapse(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, track);
        vm.IsDarkMode = !track;
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1100 };
        window.Show(); Layout();
        var group = Package(vm);
        var header = window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("effectHeader") && b.DataContext == group);
        Assert.True(group.IsExpanded);
        Assert.Equal(2, group.Effects.Count);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), b => Equals(b.Text, "2 effects"));
        var before = vm.Project;
        Click(window, header.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Classes.Contains("effectExpand")));
        Assert.False(group.IsExpanded);
        Assert.Same(before, vm.Project);
        Assert.True(header.IsEffectivelyVisible);
        Click(window, header.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Classes.Contains("effectExpand")));
        var child = group.Effects[0];
        var childHeader = window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("effectHeader") && b.DataContext == child);
        var destination = window.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Classes.Contains("effectHeader") && b.DataContext == group.Effects[1]);
        var press = childHeader.TranslatePoint(new Point(90, 16), window)!.Value;
        var drop = destination.TranslatePoint(new Point(90, destination.Bounds.Height - 2), window)!.Value;
        window.MouseDown(press, MouseButton.Left); window.MouseMove(drop); window.MouseUp(drop, MouseButton.Left); Layout();
        Assert.Same(child, group.Effects[1]);
        Assert.True(group.IsModified);
        Click(window, header.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "⋯")));
        Assert.Contains(header.GetVisualDescendants().OfType<Button>(), b => b.ContextMenu?.Items.OfType<MenuItem>().Any(m => Equals(m.Header, "Ungroup effects")) == true);
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts");
        Directory.CreateDirectory(artifacts);
        header.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "⋯")).ContextMenu!.Close();
        Layout();
        using (var frame = window.CaptureRenderedFrame()) frame!.Save(Path.Combine(artifacts, $"effect-package-{track}.png"), PngOptions.Default);
        vm.New(); window.Close(); Layout();
    }

    [AvaloniaFact]
    public async Task PackageMenusAndSaveSelectionDoNotRestructureTheCurrentChain()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false);
        var window = new MainWindow(vm); window.Show(); Layout();
        var effects = window.FindControl<Menu>("EditorMenuBar")!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Effects"));
        var submenu = effects.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Add Effect Package"));
        var command = submenu.Items.OfType<MenuItem>().Single().Command!;
        Assert.True(command.CanExecute(null));
        var before = vm.Project;
        var dialog = new SaveEffectPackageWindow(EffectPackages.Flatten(vm.FocusedEffects));
        var pending = dialog.ShowDialog<EffectPackageDefinition?>(window); Layout();
        dialog.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "PackageName").Text = "Selected effects";
        var choices = dialog.GetVisualDescendants().OfType<CheckBox>().ToArray();
        choices[0].IsChecked = false;
        dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SavePackage").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var saved = await pending;
        Assert.NotNull(saved);
        Assert.Equal(2, saved.Effects.Length);
        vm.Packages.Save(saved);
        Assert.Same(before, vm.Project);
        Assert.Equal(2, submenu.Items.Count);
        vm.ClearSelection(); Assert.False(command.CanExecute(null));
        vm.New(); window.Close(); Layout();
    }

    [AvaloniaFact]
    public async Task LibraryEditorUsesTheExistingControlsAndCancelDoesNotTouchProjectOrLibrary()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false);
        var before = vm.Project;
        var original = vm.Packages.Packages.Single();
        var owner = new Window(); owner.Show(); Layout();
        using var editor = new EffectPackageEditorWindow(vm, original);
        var pending = editor.ShowDialog<EffectPackageDefinition?>(owner); Layout();
        Assert.Contains(editor.GetVisualDescendants().OfType<EffectParameterSlider>(), s => s.Minimum < -60 && s.Maximum == 20 * Math.Log10(16));
        var inspector = editor.GetVisualDescendants().OfType<ClipInspectorView>().Single();
        var draft = (ClipInspectorViewModel)inspector.DataContext!;
        ((GainEffectEditorViewModel)draft.Effects[0]).Value = 5;
        editor.Close();
        Assert.Null(await pending);
        Assert.Same(before, vm.Project);
        Assert.Same(original, vm.Packages.Packages.Single());
        owner.Close(); Layout();
    }

    [AvaloniaFact]
    public async Task UpdatingAndResettingAppliedPackagesRequireExplicitConfirmationAndNeverChangeOtherCopies()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false);
        var first = Package(vm);
        vm.AddPackage(vm.Packages.Packages.Single());
        var second = vm.Inspector.Effects.OfType<PackageEffectEditorViewModel>().Last();
        var window = new MainWindow(vm); window.Show(); Layout();
        ((GainEffectEditorViewModel)first.Effects[0]).Value = 3;
        var before = vm.Project;
        first.Request(PackageAction.UpdateSaved); Layout();
        var confirm = window.OwnedWindows.Single();
        Click(confirm, confirm.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Cancel")));
        Assert.Equal(2, vm.Packages.Packages.Single().Effects[0].Value);
        first.Request(PackageAction.UpdateSaved); Layout();
        confirm = window.OwnedWindows.Single();
        Click(confirm, confirm.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Update")));
        Assert.Equal(3, vm.Packages.Packages.Single().Effects[0].Value);
        Assert.Equal(2, second.Package.Effects[0].Value);
        Assert.Same(before, vm.Project);
        Assert.False(first.IsModified);
        Assert.True(second.IsModified);
        second.Request(PackageAction.Reset); Layout();
        confirm = window.OwnedWindows.Single();
        Click(confirm, confirm.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Reset")));
        Assert.Equal(3, second.Package.Effects[0].Value);
        Assert.False(second.IsModified);
        vm.Undo();
        Assert.Same(before, vm.Project);
        Assert.Equal(2, second.Package.Effects[0].Value);
        Assert.Equal(3, vm.Packages.Packages.Single().Effects[0].Value);
        vm.New(); window.Close(); Layout();
    }

    [AvaloniaFact]
    public async Task LibraryManagerCreatesEditsSearchesDuplicatesAndDeletesWithoutChangingTheProject()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false);
        var before = vm.Project;
        var owner = new Window(); owner.Show(); Layout();
        var manager = new EffectPackageManagerWindow(vm); manager.Show(owner); Layout();
        void Activate(Window dialog, string content) =>
            Click(dialog, dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, content)));
        Activate(manager, "New…");
        var editor = Assert.IsType<EffectPackageEditorWindow>(manager.OwnedWindows.Single());
        editor.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "PackageName").Text = "Telephone Voice";
        Activate(editor, "Add Effect"); Layout();
        var effectsMenu = Assert.IsType<MenuFlyout>(editor.GetVisualDescendants().OfType<DropDownButton>().Single(b => b.Name == "AddPackageEffect").Flyout);
        effectsMenu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Gain")).Command!.Execute(null);
        effectsMenu.Hide(); Layout();
        Activate(editor, "Save package");
        Assert.Equal(2, vm.Packages.Packages.Count);
        var search = manager.GetVisualDescendants().OfType<TextBox>().Single();
        search.Text = "Telephone"; Layout();
        var list = manager.GetVisualDescendants().OfType<ListBox>().Single();
        Assert.Single(list.Items);
        var saved = Assert.IsType<EffectPackageDefinition>(list.SelectedItem);
        Activate(manager, "Edit…");
        editor = Assert.IsType<EffectPackageEditorWindow>(manager.OwnedWindows.Single());
        editor.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "PackageDescription").Text = "Edited description";
        Activate(editor, "Save package");
        var confirm = manager.OwnedWindows.Single();
        Activate(confirm, "Update");
        Assert.Equal("Edited description", vm.Packages.Find(saved.Id)!.Description);
        Activate(manager, "Duplicate");
        Assert.Equal(3, vm.Packages.Packages.Count);
        Activate(manager, "Delete");
        confirm = manager.OwnedWindows.Single();
        Activate(confirm, "Delete");
        Assert.Equal(2, vm.Packages.Packages.Count);
        Activate(manager, "Undo library change"); Assert.Equal(3, vm.Packages.Packages.Count);
        Activate(manager, "Redo library change"); Assert.Equal(2, vm.Packages.Packages.Count);
        Assert.Same(before, vm.Project);
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts");
        Directory.CreateDirectory(artifacts);
        using (var frame = manager.CaptureRenderedFrame()) frame!.Save(Path.Combine(artifacts, "effect-package-manager.png"), PngOptions.Default);
        manager.Close(); owner.Close(); Layout();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackageCollapseAndChildStatesSurviveFocusChangesAndResetOnNewOpen(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, track);
        var group = Package(vm);
        group.IsExpanded = false;
        group.Effects[0].IsExpanded = false;
        var path = Path.Combine(directory.Path, "collapse.audionest");
        await vm.SaveAsync(path);
        Assert.False(vm.IsDirty);
        vm.Select(vm.Project.Tracks[0].Id, track ? vm.Project.Tracks[0].Clips[0].Id : null);
        vm.Select(vm.Project.Tracks[0].Id, track ? null : vm.Project.Tracks[0].Clips[0].Id);
        Assert.Same(group, Package(vm));
        Assert.False(group.IsExpanded);
        Assert.False(group.Effects[0].IsExpanded);
        await vm.OpenAsync(path);
        vm.Select(vm.Project.Tracks[0].Id, track ? null : vm.Project.Tracks[0].Clips[0].Id);
        Assert.True(Package(vm).IsExpanded);
        Assert.True(Package(vm).Effects[0].IsExpanded);
        vm.New(); Assert.Empty(vm.Inspector.Effects);
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PackageHeaderDragMovesTheWholeGroupWithoutCountingNestedSections(bool track, bool collapsed)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, track);
        var group = Package(vm);
        group.IsExpanded = !collapsed;
        var children = group.Effects.ToArray();
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1200 };
        window.Show(); Layout();
        var headers = window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("effectHeader")).ToArray();
        var source = headers.Single(b => b.DataContext == group);
        var destination = headers.Single(b => b.DataContext == vm.Inspector.Effects[0]);
        var press = source.TranslatePoint(new Point(70, 12), window)!.Value;
        var release = destination.TranslatePoint(new Point(70, 2), window)!.Value;
        var before = vm.Project;
        window.MouseDown(press, MouseButton.Left);
        window.MouseMove(release); Layout();
        Assert.Same(before, vm.Project);
        Assert.True(group.IsReordering);
        window.MouseUp(release, MouseButton.Left); Layout();
        Assert.Same(group, vm.Inspector.Effects[0]);
        Assert.Equal(children, group.Effects.ToArray());
        vm.Undo(); Assert.Same(before, vm.Project);
        Assert.Same(group, vm.Inspector.Effects[1]);
        vm.New(); window.Close(); Layout();
    }

    [Fact]
    public async Task NewlyAppliedGroupDoesNotReuseRemovedPackageEditorsOrCollapseState()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false);
        var old = Package(vm);
        var child = (GainEffectEditorViewModel)old.Effects[0];
        old.IsExpanded = false;
        old.Remove.Execute(null);
        vm.AddPackage(vm.Packages.Packages.Single());
        var next = Package(vm);
        Assert.NotSame(old, next);
        Assert.True(next.IsExpanded);
        var project = vm.Project;
        child.Value = 5; child.MoveTo(1); old.AddEffect(EffectKind.Gain);
        Assert.Same(project, vm.Project);
    }
}
