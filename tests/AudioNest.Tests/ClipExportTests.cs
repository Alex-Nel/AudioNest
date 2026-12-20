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
using Avalonia.Interactivity;
using Avalonia.Threading;
using Xunit;

namespace AudioNest.Tests;

public sealed class ClipExportTests
{
    private sealed class Renderer : IPluginAudioRenderer
    {
        public bool Fail;
        public int Calls;
        public void Process(PluginSpec specification, IPluginAudioStream audio)
        {
            Calls++;
            if (Fail) throw new InvalidDataException("Export plugin failure");
            audio.Transform(block => { foreach (ref var sample in block) sample *= 2; });
        }
    }

    private sealed class Fixture : IDisposable
    {
        public readonly TempDirectory Directory = new();
        public readonly FakeBackend Backend = new();
        public readonly ProjectSession Session = new();
        public readonly AudioLibrary Library;
        public readonly AudioTransport Transport;
        public readonly MainViewModel Vm;
        public Fixture(IPluginAudioRenderer? renderer = null)
        {
            Library = new(Backend);
            Transport = new(Backend);
            Vm = new(Session, Library, Transport, Backend, new JsonProjectStore(),
                Path.Combine(Directory.Path, "workspace"), pluginRenderer: renderer);
        }
        public void Open(AudioProject project, AudioBuffer buffer)
        {
            Library.Add(project.Assets[0].Id, buffer);
            Session.Open(project);
        }
        public string Output => Path.Combine(Directory.Path, "clip.wav");
        public void Dispose() { Vm.Dispose(); Backend.Dispose(); Directory.Dispose(); }
    }

    private static short[] Samples(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(48000, BitConverter.ToInt32(bytes, 24));
        return Enumerable.Range(0, (bytes.Length - 44) / 2).Select(i => BitConverter.ToInt16(bytes, 44 + i * 2)).ToArray();
    }
    private static short Pcm(float sample) => (short)Math.Round(Math.Clamp(sample, -1, 1) * short.MaxValue);
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }

    [Fact]
    public async Task ExportAndSaveAsProtectOtherClipsHistoryClipboardAndSavedCopies()
    {
        using var f = new Fixture();
        var input = TestProjects.WriteWave(f.Directory.Path);
        await f.Vm.ImportAsync(input);
        var first = f.Vm.Project.Tracks[0].Clips[0];
        var firstPath = f.Vm.Project.Assets[0].Path;
        var expected = File.ReadAllBytes(firstPath);
        // A distinct second original is needed to exercise protection of other clips.
        var changed = expected.ToArray();
        changed[^1] ^= 1;
        File.WriteAllBytes(input, changed);
        await f.Vm.ImportAsync(input);
        var secondPath = f.Vm.Project.Assets[1].Path;

        async Task AssertProtected(string path, byte[] bytes)
        {
            await f.Vm.ExportClipAsync(first.Id, path);
            Assert.Contains("project audio", f.Vm.Status);
            Assert.Equal(bytes, File.ReadAllBytes(path));
            var current = f.Vm.ProjectPath;
            var dirty = f.Vm.IsDirty;
            await f.Vm.SaveAsync(path);
            Assert.Contains("project audio", f.Vm.Status);
            Assert.Equal(current, f.Vm.ProjectPath);
            Assert.Equal(dirty, f.Vm.IsDirty);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }

        await AssertProtected(Path.Combine(Path.GetDirectoryName(secondPath)!, ".", Path.GetFileName(secondPath)), changed);
        f.Vm.Undo();
        Assert.Single(f.Vm.Project.Assets);
        await AssertProtected(secondPath, changed); // Redo still owns this original.
        var saved = Path.Combine(f.Directory.Path, "session.audionest");
        await f.Vm.SaveAsync(saved);
        await AssertProtected(Assert.Single(Directory.GetFiles(saved + ".media")), expected);

        f.Vm.Select(f.Vm.Project.Tracks[0].Id, first.Id);
        f.Vm.Copy();
        f.Vm.New();
        await f.Vm.ImportAsync(input);
        await f.Vm.ExportAsync(firstPath);
        Assert.Contains("project audio", f.Vm.Status);
        await f.Vm.SaveAsync(firstPath);
        Assert.Contains("project audio", f.Vm.Status);
        Assert.Equal(expected, File.ReadAllBytes(firstPath));

        File.WriteAllText(f.Output, "ordinary previous export");
        await f.Vm.ExportAsync(f.Output);
        Assert.Equal("WAV exported.", f.Vm.Status);
        Assert.Equal(20, Samples(f.Output).Length);
    }

    [Fact]
    public void DirectWavExportCannotOverwriteItsOwnSource()
    {
        using var directory = new TempDirectory();
        var path = TestProjects.WriteWave(directory.Path);
        var original = File.ReadAllBytes(path);
        var project = TestProjects.Create() with { Assets = [new(TestProjects.AssetId, path, 10)] };
        using var buffer = TestProjects.Buffer(value: .75f);
        using var plan = new RenderPlan(project, _ => buffer);
        Assert.Throws<IOException>(() => WaveExporter.Export(plan, path));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(directory.Path));
    }

    [AvaloniaFact]
    public async Task ProtectedFileIsRejectedBeforeOverwritePromptAndCanBeCorrected()
    {
        using var f = new Fixture();
        await f.Vm.ImportAsync(TestProjects.WriteWave(f.Directory.Path));
        var window = new MainWindow(f.Vm);
        window.Show();
        f.Vm.RequestClipExport(f.Vm.Project.Tracks[0].Clips[0].Id);
        var dialog = Assert.IsType<ExportOptionsWindow>(Assert.Single(window.OwnedWindows));
        var options = Assert.IsType<ExportOptionsViewModel>(dialog.DataContext);
        options.SelectedFormat = AudioFileType.For(AudioFileFormat.Wav);
        options.Path = f.Vm.Project.Assets[0].Path;
        dialog.FindControl<Button>("ExportButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (options.CanExport && dialog.OwnedWindows.Count == 0) await Task.Delay(5, timeout.Token);
        Assert.Empty(dialog.OwnedWindows);
        Assert.Contains("project audio", options.Error);
        options.Path = f.Output;
        Assert.True(options.CanExport);
        dialog.Close(null);
        f.Vm.New();
        window.Close();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedClipExportDoesNotEvictUnrelatedPlaybackBakes(bool exportHasPlugin)
    {
        var renderer = new Renderer();
        using var f = new Fixture(renderer);
        var plugin = new EffectSpec(EffectKind.Plugin, 0, Plugin: new(PluginTechnology.Vst3, "gain", "Gain", "Tests", ""));
        var project = TestProjects.Create(10);
        var track = project.Tracks[0];
        var clip = track.Clips[0] with { Effects = exportHasPlugin ? [plugin] : [] };
        var other = clip with { Id = Guid.NewGuid(), Start = 10, Effects = [plugin] };
        f.Open(project with { Tracks = [track with { Clips = [clip, other] }] }, TestProjects.Buffer());
        var calls = renderer.Calls;
        await f.Vm.ExportClipAsync(clip.Id, f.Output);
        Assert.True(File.Exists(f.Output), f.Vm.Status);
        f.Vm.PreviewTrackMix(track.Id, null, 0.25);
        Assert.Equal(calls, renderer.Calls);
    }

    [Fact]
    public void SnapshotContainsOnlyTrimmedClipAtZeroAndRetainsProcessingWithoutEditingProject()
    {
        var project = TestProjects.Create(100, 90000);
        var track = project.Tracks[0] with { Muted = true, Solo = true, Volume = 0.7f, Pan = 0.25f };
        var clip = track.Clips[0] with
        {
            SourceOffset = 20,
            Length = 30,
            Muted = true,
            Locked = true,
            Effects = [new(EffectKind.Gain, 2)]
        };
        track = track with { Clips = [clip, clip with { Id = Guid.NewGuid(), Start = 90001 }] };
        project = project with { Tracks = [track, new AudioTrack { Solo = true }] };
        var snapshot = ClipExport.Create(project, clip.Id);
        snapshot.Validate();
        Assert.Equal(30, snapshot.Duration);
        var exportedTrack = Assert.Single(snapshot.Tracks);
        var exported = Assert.Single(exportedTrack.Clips);
        Assert.Equal(0, exported.Start);
        Assert.Equal(20, exported.SourceOffset);
        Assert.Equal(clip.Effects, exported.Effects);
        Assert.True(exported.Locked);
        Assert.False(exported.Muted);
        Assert.Equal(track with { Muted = false, Solo = false, Clips = exportedTrack.Clips }, exportedTrack);
        Assert.Equal(90000, clip.Start);
        Assert.True(project.Tracks[0].Muted);
        Assert.Throws<InvalidOperationException>(() => ClipExport.Create(project, Guid.NewGuid()));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportAppliesSourceTrimOrderedClipAndTrackMixingAndMono(bool mono)
    {
        using var f = new Fixture();
        var project = TestProjects.Create(20, 100000);
        var clip = project.Tracks[0].Clips[0] with
        {
            SourceOffset = 5,
            Length = 7,
            Muted = true,
            Volume = 0.5f,
            Pan = 0.5f,
            Effects = [new(EffectKind.Gain, 2), new(EffectKind.Gain, 10, Bypassed: true)]
        };
        project = project with
        {
            Tracks = [project.Tracks[0] with
        {
            Clips = [clip, clip with { Id = Guid.NewGuid(), Volume = 2 }],
            Muted = true, Volume = 2, Pan = -0.5f,
            Layout = mono ? TrackChannelLayout.Mono : TrackChannelLayout.Stereo,
            Effects = [new(EffectKind.Gain, 0.5f)]
        }, new AudioTrack { Solo = true }]
        };
        var source = new AudioBuffer(new DecodedAudio(new(48000, 2),
            Enumerable.Range(0, 40).Select(i => i / 2 < 5 ? 0.9f : i % 2 == 0 ? 0.2f : 0.6f).ToArray()));
        f.Open(project, source);
        await f.Vm.ExportClipAsync(clip.Id, f.Output);
        Assert.DoesNotContain("Error:", f.Vm.Status);
        var samples = Samples(f.Output);
        Assert.Equal(14, samples.Length);
        for (var i = 0; i < samples.Length; i++)
            Assert.Equal(Pcm(mono ? 0.4f : i % 2 == 0 ? 0.1f : 0.3f), samples[i]);
        Assert.Same(project, f.Vm.Project);
        Assert.False(f.Vm.IsDirty);
        Assert.False(f.Vm.CanUndo);
        Assert.Equal(0.9f, source.Sample(0, 0));
    }

    [AvaloniaFact]
    public async Task TrackNormalizerAnalyzesOnlyExportedClipNotOverlappingNeighbors()
    {
        using var f = new Fixture();
        var project = TestProjects.Create(20);
        var clip = project.Tracks[0].Clips[0] with { Length = 10, Volume = 0.1f };
        project = project with
        {
            Tracks = [project.Tracks[0] with
        {
            Clips = [clip, clip with { Id = Guid.NewGuid(), Volume = 2 }],
            Effects = [new(EffectKind.Normalizer, 0.5f)]
        }]
        };
        f.Open(project, TestProjects.Buffer(20));
        await f.Vm.ExportClipAsync(clip.Id, f.Output);
        Assert.All(Samples(f.Output), s => Assert.Equal(Pcm(0.5f), s));
    }

    [AvaloniaFact]
    public async Task PackagesAndPluginsUseIsolatedClipAndTrackChainsAndFailuresPreserveDestination()
    {
        var renderer = new Renderer();
        using var f = new Fixture(renderer);
        var plugin = new EffectSpec(EffectKind.Plugin, 0, Plugin: new(PluginTechnology.Vst3, "gain", "Gain", "Tests", ""));
        var package = EffectPackages.Apply(new EffectPackageDefinition(Guid.NewGuid(), "Export chain", "",
            [plugin, new(EffectKind.Gain, 0.5f)]));
        var project = TestProjects.Create(20, 300);
        var clip = project.Tracks[0].Clips[0] with { Length = 10, Effects = [package], Volume = 0.5f };
        project = project with
        {
            Tracks = [project.Tracks[0] with
        {
            Clips = [clip, clip with { Id = Guid.NewGuid(), Volume = 2 }],
            Volume = 2, Effects = [plugin, new(EffectKind.HardLimiter, 0.4f)]
        }]
        };
        f.Open(project, TestProjects.Buffer(20, 0.25f));
        await f.Vm.ExportClipAsync(clip.Id, f.Output);
        Assert.All(Samples(f.Output), s => Assert.Equal(Pcm(0.4f), s));
        var completed = File.ReadAllBytes(f.Output);
        // A new isolated duration forces fresh plugin preparation rather than cached full-track audio.
        var changed = project with { Tracks = [project.Tracks[0] with { Clips = [clip with { Length = 9 }] }] };
        f.Session.Open(changed);
        renderer.Fail = true;
        await f.Vm.ExportClipAsync(clip.Id, f.Output);
        Assert.Contains("Export plugin failure", f.Vm.Status);
        Assert.Equal(completed, File.ReadAllBytes(f.Output));
        Assert.Same(changed, f.Vm.Project);
        Assert.False(f.Vm.IsBusy);
        Assert.Single(System.IO.Directory.GetFiles(f.Directory.Path, "*.wav"));
    }

    [AvaloniaFact]
    public async Task ExportUsesIndependentDynamicsAndDoesNotChangePlaybackCursorSelectionOrHistory()
    {
        using var f = new Fixture();
        var project = TestProjects.Create(12000);
        var clip = project.Tracks[0].Clips[0];
        project = project with { Tracks = [project.Tracks[0] with { Effects = [new(EffectKind.Compressor, -20)] }] };
        var buffer = TestProjects.Buffer(12000, 0.7f);
        f.Open(project, buffer);
        f.Vm.Select(project.Tracks[0].Id, clip.Id);
        f.Vm.Play();
        f.Backend.Output!.Pull(2000);
        var position = f.Vm.Position;
        var stops = f.Backend.Output.Stops;
        await f.Vm.ExportClipAsync(clip.Id, f.Output);
        Assert.True(f.Transport.IsPlaying);
        Assert.Equal(position, f.Vm.Position);
        Assert.Equal(stops, f.Backend.Output.Stops);
        Assert.Equal(1, f.Backend.OutputOpens);
        Assert.Equal(clip.Id, f.Vm.SelectedClipId);
        Assert.Same(project, f.Vm.Project);
        Assert.False(f.Vm.CanUndo);
        var expected = new float[24000];
        new RenderPlan(project, _ => buffer).Render(0, expected);
        Assert.Equal(expected.Select(Pcm), Samples(f.Output));
        Assert.Equal(expected.Skip(4000).Take(200).ToArray(), f.Backend.Output.Pull(100));
    }

    [AvaloniaFact]
    public async Task ClipAndTrackDelaysStayInsideExactExportBoundary()
    {
        using var f = new Fixture();
        var project = TestProjects.Create(2000, 48000);
        var echo = new EffectSpec(EffectKind.Echo, 10, Mix: 1, Feedback: 0);
        var clip = project.Tracks[0].Clips[0] with { Length = 600, Effects = [echo] };
        project = project with { Tracks = [project.Tracks[0] with { Clips = [clip], Effects = [echo] }] };
        var samples = new float[4000];
        samples[0] = samples[1] = 0.5f;
        f.Open(project, new AudioBuffer(new DecodedAudio(new(48000, 2), samples)));
        await f.Vm.ExportClipAsync(clip.Id, f.Output);
        Assert.Equal(1200, Samples(f.Output).Length);
        Assert.All(Samples(f.Output), s => Assert.Equal(0, s)); // Serial repeats would arrive at frame 960.
    }

    [AvaloniaFact]
    public async Task ContextMenuExportsCapturedClipAndDialogCancellationLeavesProjectUntouched()
    {
        using var f = new Fixture();
        var project = TestProjects.Create(48000);
        var first = project.Tracks[0].Clips[0] with { Name = "First" };
        var second = first with { Id = Guid.NewGuid(), Start = 48000, Length = 24000, Name = "Second / take" };
        project = project with { Tracks = [project.Tracks[0] with { Clips = [first, second] }] };
        f.Open(project, TestProjects.Buffer(48000));
        f.Vm.Select(project.Tracks[0].Id, first.Id);
        f.Vm.Select(project.Tracks[0].Id, second.Id, additive: true);
        var window = new MainWindow(f.Vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        var point = canvas.TranslatePoint(new Point(120, 60), window)!.Value;
        window.MouseDown(point, MouseButton.Right); window.MouseUp(point, MouseButton.Right); Layout();
        Assert.Equal(2, f.Vm.SelectedClipIds.Count);
        var item = canvas.ContextMenu!.Items.OfType<MenuItem>().Single(i => (string)i.Header! == "Export clip…");
        f.Vm.Select(project.Tracks[0].Id, first.Id); // Later selection must not retarget the command.
        item.Command!.Execute(null);
        canvas.ContextMenu.Close(); Layout();
        var dialog = Assert.IsType<ExportOptionsWindow>(Assert.Single(window.OwnedWindows));
        var options = Assert.IsType<ExportOptionsViewModel>(dialog.DataContext);
        Assert.Equal("Second _ take.mp3", Path.GetFileName(options.Path));
        Assert.Equal("Export clip", dialog.Title);
        dialog.Close(null); Layout();
        Assert.Same(project, f.Vm.Project);
        Assert.False(f.Vm.IsDirty);
        Assert.False(File.Exists(f.Output));
        Assert.Equal(first.Id, f.Vm.SelectedClipId);
        item.Command.Execute(null); Layout();
        dialog = Assert.IsType<ExportOptionsWindow>(Assert.Single(window.OwnedWindows));
        options = Assert.IsType<ExportOptionsViewModel>(dialog.DataContext);
        options.SelectedFormat = AudioFileType.For(AudioFileFormat.Wav);
        options.Path = f.Output;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (!f.Vm.IsBusy && f.Vm.Status == "WAV exported.") finished.TrySetResult();
        }
        f.Vm.PropertyChanged += OnChanged;
        dialog.FindControl<Button>("ExportButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        f.Vm.PropertyChanged -= OnChanged;
        Assert.All(Samples(f.Output), s => Assert.Equal(Pcm(0.25f), s));
        Assert.Equal(24000 * 2, Samples(f.Output).Length);
        Assert.Same(project, f.Vm.Project);
        Assert.False(f.Vm.IsDirty);
        var completed = File.ReadAllBytes(f.Output);
        Assert.DoesNotContain(TimelineContextMenus.Clip(f.Vm, project.Tracks[0].Id, null, 0).Items.OfType<MenuItem>(),
            i => (string)i.Header! == "Export clip…");
        f.Vm.Edit("Remove exported clip", p => p with { Tracks = [p.Tracks[0] with { Clips = [first] }] });
        Assert.False(item.Command.CanExecute(null));
        item.Command.Execute(null);
        await f.Vm.ExportClipAsync(second.Id, f.Output);
        Assert.Empty(window.OwnedWindows);
        Assert.Equal(completed, File.ReadAllBytes(f.Output));
        f.Vm.New(); window.Close(); Layout();
    }

    [Theory]
    [InlineData("Voice", "Voice.mp3")]
    [InlineData("../A:B\\C?", ".._A_B_C_.mp3")]
    [InlineData("...", "Clip.mp3")]
    [InlineData("CON", "_CON.mp3")]
    public void SuggestedNamesAreSafeFilenamesAndKeepMp3Default(string name, string expected)
    {
        var options = new ExportOptionsViewModel(true, name);
        Assert.Equal(expected, Path.GetFileName(options.Path));
        Assert.Equal(AudioFileFormat.Mp3, options.SelectedFormat.Format);
    }

    [AvaloniaFact]
    public async Task BusyAndRecordingGuardsRejectClipRequestsAndConcurrentExports()
    {
        using var f = new Fixture();
        var project = TestProjects.Create(100);
        var clip = project.Tracks[0].Clips[0];
        f.Open(project, TestProjects.Buffer(100));
        var requests = 0;
        f.Vm.ClipExportRequested += _ => requests++;
        var command = TimelineContextMenus.Clip(f.Vm, project.Tracks[0].Id, clip, 1)
            .Items.OfType<MenuItem>().Single(i => (string)i.Header! == "Export clip…").Command!;
        f.Vm.Record();
        Assert.True(f.Vm.IsRecording);
        Assert.False(command.CanExecute(null));
        command.Execute(null);
        await f.Vm.ExportClipAsync(clip.Id, f.Output);
        Assert.False(File.Exists(f.Output));
        await f.Vm.StopAsync();
        var export = f.Vm.ExportClipAsync(clip.Id, f.Output);
        Assert.True(f.Vm.IsBusy);
        Assert.Contains("Exporting clip", f.Vm.StatusBarText);
        Assert.False(command.CanExecute(null));
        command.Execute(null);
        var other = Path.Combine(f.Directory.Path, "other.wav");
        await f.Vm.ExportClipAsync(clip.Id, other);
        await export;
        Assert.False(File.Exists(other));
        Assert.Equal(0, requests);
        Assert.True(command.CanExecute(null));
    }
}
