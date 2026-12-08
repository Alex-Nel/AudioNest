using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Persistence;
using AudioNest.Plugins;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PluginUI.Host;
using Xunit;

namespace AudioNest.Tests;

public sealed class TrackLayoutTests
{
    private static MainViewModel Create(FakeBackend backend, TempDirectory directory, IPluginAudioRenderer? renderer = null) =>
        new(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend), backend,
            new JsonProjectStore(), Path.Combine(directory.Path, "workspace"), pluginRenderer: renderer);
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    private static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Layout();
    }
    private static void Capture(Window window, string name)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "ui-artifacts");
        Directory.CreateDirectory(directory);
        using var frame = window.CaptureRenderedFrame();
        frame!.Save(Path.Combine(directory, name + ".png"));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectorIsExclusiveUndoableAndSelectionRefreshDoesNotEditOtherTracks(bool dark)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        var first = vm.Project.Tracks[0].Id;
        vm.AddMonoTrack();
        var second = vm.Project.Tracks[1].Id;
        vm.Select(first, null);
        vm.IsDarkMode = dark;
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Width = 1150, Height = 750 };
        window.Show(); Layout();
        var inspector = window.GetVisualDescendants().OfType<ClipInspectorView>().Single();
        var mono = inspector.FindControl<RadioButton>("TrackMonoButton")!;
        var stereo = inspector.FindControl<RadioButton>("TrackStereoButton")!;
        Assert.False(mono.IsChecked); Assert.True(stereo.IsChecked);
        foreach (var name in new[] { "ClipMuteBox", "ClipLockBox" })
            Assert.False(inspector.FindControl<CheckBox>(name)!.IsEffectivelyVisible);
        foreach (var name in new[] { "ClipVolumeSlider", "ClipPanSlider" })
            Assert.False(inspector.FindControl<ClipMixSlider>(name)!.IsEffectivelyVisible);
        Assert.True(inspector.FindControl<TextBox>("ClipNameEditor")!.IsEffectivelyVisible);
        Click(window, mono);
        Assert.Equal(TrackChannelLayout.Mono, vm.Project.Tracks[0].Layout);
        Assert.True(mono.IsChecked); Assert.False(stereo.IsChecked);
        Assert.False(vm.TrackHeaders[0].CanPan);
        Assert.Equal("MONO", vm.TrackHeaders[0].ChannelText);
        var project = vm.Project;
        Click(window, mono);
        Assert.Same(project, vm.Project);
        vm.Undo(); Layout();
        Assert.Equal(TrackChannelLayout.Stereo, vm.Project.Tracks[0].Layout);
        Assert.False(mono.IsChecked); Assert.True(stereo.IsChecked);
        vm.Redo(); Layout();
        Assert.True(mono.IsChecked); Assert.False(stereo.IsChecked);
        stereo.Focus();
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); Layout();
        Assert.Equal(TrackChannelLayout.Stereo, vm.Project.Tracks[0].Layout);
        Assert.False(mono.IsChecked); Assert.True(stereo.IsChecked);
        project = vm.Project;
        vm.Select(second, null); Layout();
        Assert.True(mono.IsChecked); Assert.False(stereo.IsChecked);
        vm.Select(first, null); Layout();
        Assert.Same(project, vm.Project);
        Assert.False(mono.IsChecked); Assert.True(stereo.IsChecked);
        Capture(window, $"track-layout-{dark}");
        window.FindControl<Grid>("EditorBody")!.ColumnDefinitions[2].Width = new GridLength(200);
        Layout();
        Assert.InRange(Math.Abs(mono.Bounds.Width - stereo.Bounds.Width), 0, 1);
        Assert.True(mono.Bounds.Width > 70);
        Capture(window, $"track-layout-narrow-{dark}");
        vm.Select(first, vm.Project.Tracks[0].Clips[0].Id); Layout();
        Assert.False(mono.IsEffectivelyVisible); Assert.False(stereo.IsEffectivelyVisible);
        Assert.True(inspector.FindControl<CheckBox>("ClipMuteBox")!.IsEffectivelyVisible);
        Assert.True(inspector.FindControl<CheckBox>("ClipLockBox")!.IsEffectivelyVisible);
        Assert.True(inspector.FindControl<ClipMixSlider>("ClipVolumeSlider")!.IsEffectivelyVisible);
        Assert.True(inspector.FindControl<ClipMixSlider>("ClipPanSlider")!.IsEffectivelyVisible);
        vm.Inspector.Properties.IsMono = true;
        Assert.Same(project, vm.Project);
        vm.ClearSelection(); Layout();
        Assert.False(mono.IsEffectivelyVisible);
        Assert.Same(project, vm.Project);
        vm.New(); window.Close(); Layout();
    }

    [AvaloniaFact]
    public async Task LayoutChangesRenderingWithoutRewritingSourcesEffectsOrSavedPanAndPersists()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend
        {
            DecodeAudio = (_, format) => new DecodedAudio(format,
                Enumerable.Range(0, 96000).Select(i => i % 2 == 0 ? 0.2f : 0.6f).ToArray())
        };
        using var vm = Create(backend, directory);
        var source = TestProjects.WriteWave(directory.Path);
        var sourceBytes = await File.ReadAllBytesAsync(source);
        await vm.ImportAsync(source);
        var id = vm.Project.Tracks[0].Id;
        vm.Edit("Setup", p => ProjectEdits.UpdateTrack(p, id, t => t with
        {
            Pan = 0.5f,
            Volume = 0.5f,
            Effects = [new EffectSpec(EffectKind.Gain, 2)],
            Clips = [t.Clips[0] with { Pan = -0.5f, Volume = 0.5f, Effects = [new EffectSpec(EffectKind.Gain, 2)] }]
        }));
        vm.Select(id, null);
        var original = vm.Project;
        var buffer = vm.Buffer(original.Assets[0].Id);
        vm.StartPlayback();
        var output = backend.Output!;
        var before = output.Pull(1);
        Assert.Equal(0.1f, before[0], 5); Assert.Equal(0.3f, before[1], 5);
        vm.Inspector.Properties.IsMono = true;
        Assert.True(vm.CanPause); Assert.Same(output, backend.Output);
        Assert.Equal(1, backend.OutputOpens);
        var mono = output.Pull(1);
        Assert.All(mono, s => Assert.Equal(0.4f, s, 5));
        var track = vm.Project.Tracks[0];
        Assert.Equal(original.Tracks[0] with { Layout = TrackChannelLayout.Mono }, track);
        Assert.Equal(original.Assets, vm.Project.Assets);
        Assert.Same(buffer, vm.Buffer(original.Assets[0].Id));
        Assert.False(vm.TrackHeaders[0].CanPan);
        vm.Inspector.Properties.IsStereo = true;
        Assert.Equal(original.Tracks[0], vm.Project.Tracks[0]);
        Assert.Equal(before, output.Pull(1));
        Assert.Equal(0.5, vm.TrackHeaders[0].Pan);
        vm.Inspector.Properties.IsMono = true;
        var path = Path.Combine(directory.Path, "layout.audionest");
        await vm.SaveAsync(path);
        await vm.OpenAsync(path);
        var loaded = vm.Project.Tracks[0];
        Assert.Equal(track with { Effects = loaded.Effects, Clips = loaded.Clips }, loaded);
        Assert.Equal(track.Effects.ToArray(), loaded.Effects.ToArray());
        Assert.Equal(track.Clips[0] with { Effects = loaded.Clips[0].Effects }, loaded.Clips[0]);
        Assert.Equal(track.Clips[0].Effects.ToArray(), loaded.Clips[0].Effects.ToArray());
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(source));
        Assert.Equal(2, backend.DecodeCalls); // Import and reopen only, never a layout edit.
    }

    [AvaloniaFact]
    public async Task SwitchingLayoutCancelsPendingMixAndEffectReleasesWithoutAddingHistory()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 };
        using var vm = Create(backend, directory);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        var id = vm.Project.Tracks[0].Id;
        vm.Select(id, null);
        vm.AddEffect(EffectKind.Gain);
        var gain = Assert.IsType<GainEffectEditorViewModel>(vm.Inspector.Effects[0]);
        var original = vm.Project;
        vm.StartPlayback();
        vm.TrackHeaders[0].BeginPanAdjustment(); vm.TrackHeaders[0].Pan = 0.8;
        vm.Inspector.Properties.BeginAdjustment(false); vm.Inspector.Properties.Volume = 0.2;
        gain.BeginAdjustment(); gain.Value = 0;
        vm.Inspector.Properties.IsMono = true;
        var switched = vm.Project;
        vm.TrackHeaders[0].EndAdjustment();
        vm.Inspector.Properties.EndAdjustment();
        gain.EndAdjustment();
        Assert.Same(switched, vm.Project);
        Assert.Equal(original.Tracks[0] with { Layout = TrackChannelLayout.Mono }, switched.Tracks[0]);
        Assert.Contains(backend.Output!.Pull(16), s => s != 0);
        vm.Undo();
        Assert.Same(original, vm.Project);
        vm.SetTrackLayout(id, TrackChannelLayout.Stereo);
        vm.SetTrackLayout(Guid.NewGuid(), TrackChannelLayout.Mono);
        vm.SetTrackLayout(id, (TrackChannelLayout)7);
        vm.Inspector.Properties.IsStereo = false;
        Assert.Same(original, vm.Project);
        vm.Redo();
        Assert.Same(switched, vm.Project); // No-op/invalid requests preserved redo.
    }

    [AvaloniaFact]
    public async Task RecordingDisablesTheSelectorAndRejectsLayoutEdits()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        vm.AddTrack();
        var id = vm.Project.Tracks[0].Id;
        vm.Select(id, null);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        vm.Record(); Layout();
        var original = vm.Project;
        var inspector = window.GetVisualDescendants().OfType<ClipInspectorView>().Single();
        Assert.False(inspector.FindControl<RadioButton>("TrackMonoButton")!.IsEffectivelyEnabled);
        vm.Inspector.Properties.IsMono = true;
        vm.SetTrackLayout(id, TrackChannelLayout.Mono);
        Assert.Same(original, vm.Project);
        await vm.StopAsync();
        vm.New(); window.Close(); Layout();
    }

    private sealed class LayoutRenderer : IPluginAudioRenderer
    {
        public int Calls;
        public bool Fail;
        public float[] Render(PluginSpec specification, float[] input, int sampleRate)
        {
            Calls++;
            if (Fail) throw new InvalidDataException("Layout preparation failed");
            return input.ToArray();
        }
    }

    [AvaloniaFact]
    public async Task PluginLayoutPreparationFailureKeepsHistoryPlaybackAndSelectorConsistent()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 };
        var renderer = new LayoutRenderer();
        using var vm = Create(backend, directory, renderer);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        var id = vm.Project.Tracks[0].Id;
        var plugin = new EffectSpec(EffectKind.Plugin, 0,
            Plugin: new PluginSpec(PluginTechnology.Vst3, "test-layout", "Test", "Tests", ""));
        vm.Edit("Plugins", p => ProjectEdits.UpdateTrack(p, id, t => t with
        {
            Effects = [plugin],
            Clips = [t.Clips[0] with { Effects = [plugin] }]
        }));
        Assert.Equal(2, renderer.Calls);
        vm.Select(id, null);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var inspector = window.GetVisualDescendants().OfType<ClipInspectorView>().Single();
        var mono = inspector.FindControl<RadioButton>("TrackMonoButton")!;
        var stereo = inspector.FindControl<RadioButton>("TrackStereoButton")!;
        var original = vm.Project;
        vm.StartPlayback();
        var output = backend.Output!;
        renderer.Fail = true;
        Click(window, mono);
        Assert.Same(original, vm.Project);
        Assert.True(vm.CanPause); Assert.Same(output, backend.Output);
        Assert.StartsWith("Error:", vm.Status);
        Assert.False(mono.IsChecked); Assert.True(stereo.IsChecked);
        Assert.Contains(output.Pull(16), s => s != 0);
        renderer.Fail = false;
        Click(window, mono);
        Assert.Equal(5, renderer.Calls); // Two initial, one failed, two new mono chains.
        Assert.True(mono.IsChecked); Assert.False(stereo.IsChecked);
        vm.Undo(); Layout();
        Assert.Same(original, vm.Project);
        Assert.False(mono.IsChecked); Assert.True(stereo.IsChecked);
        vm.New(); window.Close(); Layout();
    }
}
