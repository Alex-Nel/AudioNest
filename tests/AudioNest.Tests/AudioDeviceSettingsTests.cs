using System.Text.Json;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Hardware.SoundFlow;
using AudioNest.Persistence;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Xunit;

namespace AudioNest.Tests;

public sealed class AudioDeviceSettingsTests
{
    private static AudioDeviceSettings Chosen => new(new("mic", "USB microphone"), new("speakers", "USB speakers"));
    private sealed class Fixture : IDisposable
    {
        public readonly TempDirectory Directory = new();
        public readonly FakeBackend Backend = new()
        {
            InputDevices = [new("mic", "USB microphone", false), new("input-default", "Built-in microphone", true)],
            OutputDevices = [new("speakers", "USB speakers", false), new("output-default", "Built-in speakers", true)]
        };
        public readonly ProjectSession Session = new();
        public readonly AudioTransport Transport;
        public readonly AudioLibrary Library;
        public readonly AudioDeviceSettingsStore Settings;
        public readonly MainViewModel Vm;
        public Fixture()
        {
            Settings = new(Directory.Path);
            Transport = new(Backend);
            Library = new(Backend);
            Vm = new(Session, Library, Transport, Backend, new JsonProjectStore(),
                Path.Combine(Directory.Path, "Media"), audioDevices: Settings);
        }
        public void Populate()
        {
            Library.Add(TestProjects.AssetId, TestProjects.Buffer(48000));
            Session.Open(TestProjects.Create(48000));
        }
        public string SettingsPath => Path.Combine(Directory.Path, "audio-devices.json");
        public void Dispose() { Vm.Dispose(); Backend.Dispose(); Directory.Dispose(); }
    }
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    private static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Layout();
    }

    [Fact]
    public void StoreDefaultsAndRoundTripsBothDevicesAndSystemDefaultsOutsideProjects()
    {
        using var directory = new TempDirectory();
        var store = new AudioDeviceSettingsStore(directory.Path);
        Assert.Null(store.LoadError);
        Assert.Equal(new(), store.Current);
        store.Save(Chosen);
        Assert.Equal(Chosen, new AudioDeviceSettingsStore(directory.Path).Current);
        var path = Path.Combine(directory.Path, "audio-devices.json");
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(1, json.RootElement.GetProperty("version").GetInt32());
        Assert.Equal("mic", json.RootElement.GetProperty("devices").GetProperty("input").GetProperty("id").GetString());
        store.Save(new());
        Assert.Equal(new(), new AudioDeviceSettingsStore(directory.Path).Current);
        Assert.Single(System.IO.Directory.GetFiles(directory.Path));
    }

    [Fact]
    public void ExistingDeviceSettingsWithoutModesKeepDevicesAndDefaultToStereo()
    {
        using var directory = new TempDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "audio-devices.json"),
            """{"version":1,"devices":{"input":{"id":"mic","name":"USB microphone"},"output":{"id":"speakers","name":"USB speakers"}}}""");
        var store = new AudioDeviceSettingsStore(directory.Path);
        Assert.Null(store.LoadError);
        Assert.Equal(Chosen, store.Current);
        Assert.False(store.Current.MonoInput);
        Assert.False(store.Current.MonoOutput);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{\"version\":999,\"devices\":{}}")]
    [InlineData("{\"version\":1,\"devices\":null}")]
    [InlineData("{\"version\":1,\"devices\":{\"input\":{\"id\":\"\",\"name\":\"Invalid\"}}}")]
    public void InvalidSettingsUseDefaultsAndAreNotOverwritten(string text)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "audio-devices.json");
        File.WriteAllText(path, text);
        var store = new AudioDeviceSettingsStore(directory.Path);
        Assert.NotNull(store.LoadError);
        Assert.Equal(new(), store.Current);
        Assert.Throws<InvalidDataException>(() => store.Save(Chosen));
        Assert.Equal(text, File.ReadAllText(path));
    }

    [Fact]
    public void OversizedAndInvalidPreferencesAreRejected()
    {
        using var directory = new TempDirectory();
        File.WriteAllText(Path.Combine(directory.Path, "audio-devices.json"), new string(' ', 65537));
        Assert.NotNull(new AudioDeviceSettingsStore(directory.Path).LoadError);
        Assert.Throws<InvalidDataException>(() => new AudioDeviceSettings(new("", "Mic")).Validate());
        Assert.Throws<InvalidDataException>(() => new AudioDeviceSettings(Output: new("ok", "")).Validate());
    }

    [Fact]
    public void StoreFailurePreservesCurrentPreferencesAndOriginalFile()
    {
        using var directory = new TempDirectory();
        var store = new AudioDeviceSettingsStore(directory.Path);
        store.Save(Chosen);
        var path = Path.Combine(directory.Path, "audio-devices.json");
        var original = File.ReadAllBytes(path);
        using (new BlockedFileReplacement(path))
        {
            var error = Record.Exception(() => store.Save(new()));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Equal(Chosen, store.Current);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Single(System.IO.Directory.GetFiles(directory.Path));
    }

    [AvaloniaFact]
    public void StartupDoesNotEnumerateOrOpenDevicesAndSavedChoicesLoadOnRestart()
    {
        using var f = new Fixture();
        Assert.Equal(0, f.Backend.InputEnumerations);
        Assert.Equal(0, f.Backend.OutputEnumerations);
        Assert.Equal(0, f.Backend.OutputOpens);
        Assert.Null(f.Backend.Recording);
        Assert.Null(f.Vm.ApplyAudioDevices(Chosen));
        var reloaded = new AudioDeviceSettingsStore(f.Directory.Path);
        var transport = new AudioTransport(f.Backend);
        using var restarted = new MainViewModel(new ProjectSession(), new AudioLibrary(f.Backend), transport,
            f.Backend, new JsonProjectStore(), Path.Combine(f.Directory.Path, "Media"), audioDevices: reloaded);
        Assert.Equal(Chosen, restarted.AudioDevices.Current);
        Assert.Equal("speakers", transport.OutputDeviceId);
        Assert.Equal(0, f.Backend.OutputOpens);
        Assert.Null(f.Backend.Recording);
    }

    [AvaloniaFact]
    public async Task SelectedDevicesAreUsedAcrossNewOpenHistoryRateChangesAndExports()
    {
        using var f = new Fixture();
        await f.Vm.ImportAsync(TestProjects.WriteWave(f.Directory.Path));
        var project = f.Vm.Project;
        var undo = f.Vm.CanUndo;
        var selected = f.Vm.SelectedClipId;
        Assert.Null(f.Vm.ApplyAudioDevices(Chosen));
        Assert.Same(project, f.Vm.Project);
        Assert.Equal(undo, f.Vm.CanUndo);
        Assert.Equal(selected, f.Vm.SelectedClipId);
        var path = Path.Combine(f.Directory.Path, "project.audionest");
        await f.Vm.SaveAsync(path);
        Assert.DoesNotContain("USB", File.ReadAllText(path));
        f.Vm.New();
        Assert.Equal(Chosen, f.Settings.Current);
        await f.Vm.OpenAsync(path);
        Assert.Equal(Chosen, f.Settings.Current);
        f.Vm.Play();
        Assert.Equal("speakers", f.Backend.OutputDeviceId);
        f.Vm.Pause();
        await f.Vm.ChangeSampleRateAsync(44100);
        Assert.Equal(Chosen, f.Settings.Current);
        f.Vm.Undo();
        f.Vm.Redo();
        f.Vm.Play();
        Assert.Equal("speakers", f.Backend.OutputDeviceId);
        Assert.Equal(44100, f.Backend.OutputFormat!.Value.SampleRate);
        f.Vm.Record();
        Assert.Equal("mic", f.Backend.InputDeviceId);
        Assert.Equal(new PcmFormat(44100, 2), f.Backend.RecordingFormat);
        await f.Vm.StopAsync();
        var outputOpens = f.Backend.OutputOpens;
        await f.Vm.ExportAsync(Path.Combine(f.Directory.Path, "mix.wav"));
        Assert.Equal(outputOpens, f.Backend.OutputOpens);
        Assert.Equal(Chosen, f.Settings.Current);
    }

    [AvaloniaFact]
    public void OutputChangesPauseAndDisposeWithoutMovingCursorAndInputOnlyChangesKeepPlaying()
    {
        using var f = new Fixture();
        f.Populate();
        f.Vm.Seek(123);
        f.Vm.Play();
        var output = f.Backend.Output!;
        output.Pull(100);
        var position = f.Vm.Position;
        Assert.Null(f.Vm.ApplyAudioDevices(new(Chosen.Input)));
        Assert.True(f.Transport.IsPlaying);
        Assert.Same(output, f.Backend.Output);
        Assert.Equal(0, output.Stops);
        Assert.Null(f.Vm.ApplyAudioDevices(Chosen));
        Assert.False(f.Transport.IsPlaying);
        Assert.False(output.Started);
        Assert.Equal(position, f.Vm.Position);
        Assert.Equal(1, f.Backend.OutputOpens);
        f.Vm.Play();
        Assert.Equal("speakers", f.Backend.OutputDeviceId);
        Assert.NotSame(output, f.Backend.Output);
        output = f.Backend.Output!;
        Assert.Null(f.Vm.ApplyAudioDevices(Chosen));
        Assert.True(f.Transport.IsPlaying);
        Assert.Equal(0, output.Stops);
        Assert.Null(f.Vm.ApplyAudioDevices(new()));
        Assert.False(f.Transport.IsPlaying);
        f.Vm.Play();
        Assert.Null(f.Backend.OutputDeviceId);
        Assert.Equal(position, f.Vm.Position);
    }

    [AvaloniaFact]
    public async Task ChannelModesApplyIndependentlyAndMonoPlaybackFoldsOnlyTheFinalMix()
    {
        using var f = new Fixture();
        var samples = new float[2049 * 2];
        for (var frame = 0; frame < 2049; frame++)
        {
            samples[frame * 2] = frame / 4096f;
            samples[frame * 2 + 1] = -0.25f;
        }
        f.Library.Add(TestProjects.AssetId, new AudioBuffer(new DecodedAudio(new(48000, 2), samples)));
        f.Session.Open(TestProjects.Create(2049));
        var project = f.Vm.Project;
        f.Vm.Play();
        Assert.Equal(new[] { 0f, -0.25f }, f.Backend.Output!.Pull(1));
        var draft = f.Vm.CreateAudioDeviceOptions();
        draft.MonoInput = true;
        Assert.True(draft.Apply());
        Assert.True(f.Transport.IsPlaying);
        Assert.Equal(1, f.Backend.OutputOpens);

        draft = f.Vm.CreateAudioDeviceOptions();
        draft.MonoOutput = true;
        Assert.True(draft.Apply());
        Assert.False(f.Transport.IsPlaying);
        Assert.Equal(1, f.Vm.Position);
        Assert.Same(project, f.Vm.Project);
        Assert.Equal(new AudioDeviceSettings(MonoInput: true, MonoOutput: true),
            new AudioDeviceSettingsStore(f.Directory.Path).Current);
        f.Vm.Play();
        Assert.Equal(new PcmFormat(48000, 1), f.Backend.OutputFormat);
        var mono = f.Backend.Output!.Pull(2050);
        Assert.Equal(2050, mono.Length);
        for (var i = 0; i < 2048; i++) Assert.Equal(((i + 1) / 4096f - 0.25f) / 2, mono[i]);
        Assert.Equal(0, mono[^2]);
        Assert.Equal(0, mono[^1]);
        Assert.Equal(2049, f.Vm.Position);
        Assert.False(f.Transport.IsPlaying);

        var path = Path.Combine(f.Directory.Path, "stereo.wav");
        await f.Vm.ExportAsync(path);
        using (var reader = new BinaryReader(File.OpenRead(path)))
        {
            reader.BaseStream.Position = 22;
            Assert.Equal(2, reader.ReadInt16());
            reader.BaseStream.Position = 44;
            Assert.Equal(0, reader.ReadInt16());
            Assert.Equal(-8192, reader.ReadInt16());
        }
        Assert.Null(f.Vm.ApplyAudioDevices(new(MonoInput: true)));
        f.Vm.Play();
        Assert.Equal(new[] { 0f, -0.25f }, f.Backend.Output!.Pull(1));
        f.Vm.SetTrackLayout(project.Tracks[0].Id, TrackChannelLayout.Mono);
        var centered = f.Backend.Output.Pull(1);
        Assert.Equal((1 / 4096f - 0.25f) / 2, centered[0]);
        Assert.Equal(centered[0], centered[1]);
    }

    [AvaloniaFact]
    public async Task RecordingChannelsFollowInputModeEvenOnAMonoTrack()
    {
        using var f = new Fixture();
        f.Vm.SetTrackLayout(f.Vm.Project.Tracks[0].Id, TrackChannelLayout.Mono);
        Assert.Null(f.Vm.ApplyAudioDevices(new(MonoInput: true)));
        f.Vm.Record();
        Assert.Equal(new PcmFormat(48000, 1), f.Backend.RecordingFormat);
        await f.Vm.StopAsync();
        Assert.Null(f.Vm.ApplyAudioDevices(new(MonoOutput: true)));
        f.Vm.Record();
        Assert.Equal(new PcmFormat(48000, 2), f.Backend.RecordingFormat);
        await f.Vm.StopAsync();
    }

    [AvaloniaFact]
    [Trait("Category", "NativeCodec")]
    public async Task StereoTakeRecordedOnMonoTrackRetainsBothChannelsAfterSaveAndReopen()
    {
        using var f = new Fixture();
        using var codec = new SoundFlowBackend();
        f.Backend.DecodeAudio = (path, format) => codec.Decode(path, format);
        var trackId = f.Vm.Project.Tracks[0].Id;
        f.Vm.SetTrackLayout(trackId, TrackChannelLayout.Mono);
        f.Vm.Record();
        Assert.Equal(new PcmFormat(48000, 2), f.Backend.RecordingFormat);

        // Stand in for the microphone with a real stereo WAV at the recorder's path.
        var take = Assert.Single(Directory.GetFiles(Path.Combine(f.Directory.Path, "Media"), "*.wav"));
        var samples = new float[480 * 2];
        for (var i = 0; i < samples.Length; i += 2)
        {
            samples[i] = 0.25f;
            samples[i + 1] = 0.75f;
        }
        var buffer = new AudioBuffer(new DecodedAudio(new(48000, 2), samples));
        WaveExporter.Export(new RenderPlan(TestProjects.Create(480), _ => buffer), take);
        var original = await File.ReadAllBytesAsync(take);
        await f.Vm.StopAsync();
        var project = Path.Combine(f.Directory.Path, "recording.audionest");
        await f.Vm.SaveAsync(project);
        f.Vm.New();
        File.Delete(take);
        await f.Vm.OpenAsync(project);
        Assert.Equal(TrackChannelLayout.Mono, Assert.Single(f.Vm.Project.Tracks).Layout);
        var savedTake = Assert.Single(f.Vm.Project.Assets).Path;
        Assert.Equal(original, await File.ReadAllBytesAsync(savedTake));

        f.Vm.Play();
        var output = f.Backend.Output!;
        Assert.All(output.Pull(1), sample => Assert.Equal(0.5f, sample, 4));
        f.Vm.SetTrackLayout(trackId, TrackChannelLayout.Stereo);
        var stereo = output.Pull(1);
        Assert.Equal(0.25f, stereo[0], 4);
        Assert.Equal(0.75f, stereo[1], 4);
        Assert.Equal(original, await File.ReadAllBytesAsync(savedTake));
    }

    [AvaloniaFact]
    public async Task RecordingAndBusyGuardsPreventChangesWithoutChangingSettings()
    {
        using var f = new Fixture();
        f.Populate();
        f.Vm.Record();
        Assert.NotNull(f.Vm.ApplyAudioDevices(Chosen));
        Assert.Equal(new(), f.Settings.Current);
        Assert.True(f.Vm.IsRecording);
        var draft = f.Vm.CreateAudioDeviceOptions();
        draft.Input = draft.Inputs[1];
        Assert.False(draft.CanApply);
        Assert.False(draft.Apply());
        await f.Vm.StopAsync();
        var export = f.Vm.ExportAsync(Path.Combine(f.Directory.Path, "mix.wav"));
        Assert.True(f.Vm.IsBusy);
        Assert.NotNull(f.Vm.ApplyAudioDevices(Chosen));
        await export;
        Assert.Equal(new(), f.Settings.Current);
        Assert.False(File.Exists(f.SettingsPath));
    }

    [AvaloniaFact]
    public void MissingAndReorderedDevicesDoNotRetargetSavedChoicesAndRefreshPreservesDraft()
    {
        using var f = new Fixture();
        Assert.Null(f.Vm.ApplyAudioDevices(Chosen));
        f.Backend.InputDevices = f.Backend.InputDevices.Reverse().ToArray();
        var draft = f.Vm.CreateAudioDeviceOptions();
        Assert.Equal("mic", draft.Input!.Id);
        Assert.Equal("speakers", draft.Output!.Id);
        Assert.False(draft.CanApply);
        draft.Input = draft.Inputs[0];
        draft.Refresh();
        Assert.Null(draft.Input!.Id);
        Assert.True(draft.CanApply);
        f.Backend.OutputDevices = [];
        draft.Refresh();
        Assert.False(draft.Output!.Available);
        Assert.Contains("unavailable", draft.Availability);
        Assert.False(draft.CanApply);
        Assert.Equal(Chosen, f.Settings.Current);
        f.Backend.OutputDevices = [new("speakers", "Renamed USB speakers", true)];
        draft.Refresh();
        Assert.True(draft.Output!.Available);
        Assert.Equal("speakers", draft.Output.Id);
        Assert.True(draft.Apply());
        Assert.Null(f.Settings.Current.Input);
        Assert.Equal("Renamed USB speakers", f.Settings.Current.Output!.Name);
    }

    [AvaloniaFact]
    public async Task UnavailableExplicitDevicesFailWithoutFallingBackAndReconnectUsesSavedChoice()
    {
        using var f = new Fixture();
        f.Populate();
        Assert.Null(f.Vm.ApplyAudioDevices(Chosen));
        f.Backend.OutputDevices = [new("other", "Other output", true)];
        f.Backend.InputDevices = [new("other", "Other input", true)];
        f.Vm.Play();
        Assert.Contains("unavailable", f.Vm.Status);
        Assert.False(f.Transport.IsPlaying);
        Assert.Equal(0, f.Backend.OutputOpens);
        f.Vm.Record();
        Assert.Contains("unavailable", f.Vm.Status);
        Assert.False(f.Vm.IsRecording);
        Assert.Null(f.Backend.Recording);
        Assert.Equal(Chosen, f.Settings.Current);
        f.Backend.OutputDevices = [new("speakers", "USB speakers", true)];
        f.Backend.InputDevices = [new("mic", "USB microphone", true)];
        f.Vm.Play();
        Assert.True(f.Transport.IsPlaying);
        Assert.Equal("speakers", f.Backend.OutputDeviceId);
        f.Vm.Record();
        Assert.True(f.Vm.IsRecording);
        Assert.Equal("mic", f.Backend.InputDeviceId);
        await f.Vm.StopAsync();
    }

    [AvaloniaFact]
    public void EnumerationFailureAndEmptyListsAreRecoverableWithoutCaptureOrOutput()
    {
        using var f = new Fixture();
        f.Backend.FailEnumeration = true;
        var draft = f.Vm.CreateAudioDeviceOptions();
        Assert.Contains("enumeration failure", draft.Error);
        Assert.False(draft.CanApply);
        f.Backend.FailEnumeration = false;
        f.Backend.InputDevices = [];
        f.Backend.OutputDevices = [];
        draft.Refresh();
        Assert.Empty(draft.Error);
        Assert.Null(Assert.Single(draft.Inputs).Id);
        Assert.Null(Assert.Single(draft.Outputs).Id);
        Assert.Null(f.Backend.Recording);
        Assert.Equal(0, f.Backend.OutputOpens);
    }

    [AvaloniaFact]
    public void ApplyRevalidatesDevicesAndFailedSaveDoesNotPausePlaybackOrChangePreferences()
    {
        using var f = new Fixture();
        f.Populate();
        Assert.Null(f.Vm.ApplyAudioDevices(Chosen));
        f.Vm.Play();
        var output = f.Backend.Output!;
        using (new BlockedFileReplacement(f.SettingsPath))
        {
            Assert.NotNull(f.Vm.ApplyAudioDevices(new()));
            Assert.Equal(Chosen, f.Settings.Current);
            Assert.True(f.Transport.IsPlaying);
            Assert.Equal(0, output.Stops);
        }
        var draft = f.Vm.CreateAudioDeviceOptions();
        draft.Output = draft.Outputs[0];
        f.Backend.InputDevices = [];
        Assert.False(draft.Apply());
        Assert.Contains("unavailable", draft.Error);
        Assert.True(f.Transport.IsPlaying);
        f.Backend.InputDevices = [new("mic", "Duplicate", false), new("mic", "Duplicate", true)];
        Assert.NotNull(f.Vm.ApplyAudioDevices(Chosen));
        Assert.Equal(Chosen, f.Settings.Current);
        draft.Refresh();
        Assert.False(draft.Input!.Available);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditMenuDialogSupportsApplyCancelRefreshAndSharedTheme(bool dark)
    {
        using var f = new Fixture();
        f.Vm.IsDarkMode = dark;
        var project = f.Vm.Project;
        var window = new MainWindow(f.Vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var edit = window.FindControl<Menu>("EditorMenuBar")!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Edit"));
        var command = edit.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Input/Output Devices…")).Command!;
        command.Execute(null); Layout();
        var dialog = Assert.IsType<AudioDevicesWindow>(Assert.Single(window.OwnedWindows));
        var model = Assert.IsType<AudioDeviceOptionsViewModel>(dialog.DataContext);
        Assert.Equal("Input/Output Devices", dialog.Title);
        Assert.False(dialog.FindControl<Button>("ApplyDevicesButton")!.IsEnabled);
        var monoInput = dialog.FindControl<RadioButton>("InputMonoButton")!;
        var stereoInput = dialog.FindControl<RadioButton>("InputStereoButton")!;
        var monoOutput = dialog.FindControl<RadioButton>("OutputMonoButton")!;
        var stereoOutput = dialog.FindControl<RadioButton>("OutputStereoButton")!;
        Assert.False(monoInput.IsChecked);
        Assert.False(monoOutput.IsChecked);
        Assert.True(stereoInput.IsChecked);
        Assert.True(stereoOutput.IsChecked);
        Click(dialog, monoInput);
        Assert.False(stereoInput.IsChecked);
        Click(dialog, monoOutput);
        Assert.True(monoInput.IsChecked);
        Assert.True(monoOutput.IsChecked);
        Assert.False(stereoOutput.IsChecked);
        Click(dialog, stereoInput);
        Click(dialog, stereoOutput);
        Assert.False(model.CanApply);
        Click(dialog, monoInput);
        Assert.True(model.MonoInput);
        Assert.False(model.MonoOutput);
        Assert.True(dialog.FindControl<Button>("ApplyDevicesButton")!.IsEnabled);
        var input = dialog.FindControl<ComboBox>("InputDeviceBox")!;
        var outputLabel = dialog.FindControl<TextBlock>("OutputDeviceLabel")!;
        Assert.InRange(outputLabel.Bounds.Top - input.Bounds.Bottom, 25, 27);
        var output = dialog.FindControl<ComboBox>("OutputDeviceBox")!;
        var note = dialog.FindControl<TextBlock>("AudioDevicesNote")!;
        Assert.InRange(note.Bounds.Top - output.Bounds.Bottom, 25, 27);
        Assert.StartsWith("Note: ", note.Text);
        input.SelectedItem = model.Inputs.Single(c => c.Id == "mic");
        Layout();
        Click(dialog, dialog.FindControl<Button>("RefreshDevicesButton")!);
        Assert.Equal("mic", model.Input!.Id);
        Assert.True(monoInput.IsChecked);
        Assert.Equal(0, f.Backend.OutputOpens);
        Assert.Null(f.Backend.Recording);
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts");
        System.IO.Directory.CreateDirectory(artifacts);
        using (var frame = dialog.CaptureRenderedFrame()) frame!.Save(Path.Combine(artifacts, $"audio-devices-{dark}.png"), PngOptions.Default);
        Click(dialog, dialog.FindControl<Button>("CancelDevicesButton")!);
        Assert.Equal(new(), f.Settings.Current);
        Assert.False(File.Exists(f.SettingsPath));
        command.Execute(null); Layout();
        dialog = Assert.IsType<AudioDevicesWindow>(Assert.Single(window.OwnedWindows));
        model = Assert.IsType<AudioDeviceOptionsViewModel>(dialog.DataContext);
        dialog.FindControl<ComboBox>("InputDeviceBox")!.SelectedItem = model.Inputs.Single(c => c.Id == "mic");
        dialog.FindControl<ComboBox>("OutputDeviceBox")!.SelectedItem = model.Outputs.Single(c => c.Id == "speakers");
        Layout();
        Click(dialog, dialog.FindControl<RadioButton>("OutputMonoButton")!);
        Assert.True(dialog.FindControl<Button>("ApplyDevicesButton")!.IsEnabled);
        Click(dialog, dialog.FindControl<Button>("ApplyDevicesButton")!);
        Assert.Empty(window.OwnedWindows);
        Assert.Equal(Chosen with { MonoOutput = true }, f.Settings.Current);
        command.Execute(null); Layout();
        dialog = Assert.IsType<AudioDevicesWindow>(Assert.Single(window.OwnedWindows));
        Assert.True(dialog.FindControl<RadioButton>("InputStereoButton")!.IsChecked);
        Assert.True(dialog.FindControl<RadioButton>("OutputMonoButton")!.IsChecked);
        Click(dialog, dialog.FindControl<Button>("CancelDevicesButton")!);
        Assert.Same(project, f.Vm.Project);
        Assert.False(f.Vm.IsDirty);
        Assert.False(f.Vm.CanUndo);
        f.Vm.Record(); Layout();
        Assert.False(command.CanExecute(null));
        await f.Vm.StopAsync();
        f.Vm.New();
        window.Close(); Layout();
    }
}
