using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Persistence;
using AudioNest.Plugins;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PluginUI.Host;

namespace AudioNest.PluginSmoke;

internal static class PackageSmoke
{
    public static async Task RunAsync(Window owner, string directory, PluginRegistry registry)
    {
        using var backend = new PreparationBackend();
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend),
            backend, new JsonProjectStore(), Path.Combine(directory, "media"), registry);
        var plugin = registry.EnabledEffects.Single(p => p.Description.Format == PluginFormat.Vst3);
        var spec = plugin.Specification;
        using (var native = new PluginSession(plugin, spec)) spec = spec with { State = native.CaptureState() };
        var definition = new EffectPackageDefinition(Guid.NewGuid(), "Native package smoke", "Built-in and native state",
            [new EffectSpec(EffectKind.Gain, 2), new EffectSpec(EffectKind.Plugin, 0, Plugin: spec), new EffectSpec(EffectKind.HardLimiter, 0.2f)]);
        vm.Packages.Save(definition);
        var file = Path.Combine(directory, "package.audiopack");
        vm.Packages.Export(definition.Id, file);
        vm.Packages.Import(file);
        if (vm.Packages.Packages.Count != 2) throw new InvalidOperationException("Package import failed.");
        var input = Path.Combine(directory, "source.wav");
        File.WriteAllText(input, "Smoke backend supplies controlled PCM.");
        await vm.ImportAsync(input);
        vm.Select(vm.Project.Tracks[0].Id, vm.Project.Tracks[0].Clips[0].Id);
        vm.AddPackage(definition);
        var group = (PackageEffectEditorViewModel)vm.Inspector.Effects.Single();
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1000 };
        window.Show(owner);
        await Task.Delay(150);
        await VerifyAudioDevicesAsync(window, vm, directory);
        var trackId = vm.Project.Tracks[0].Id;
        vm.Select(trackId, null);
        await Task.Delay(50);
        var trackInspector = window.GetVisualDescendants().OfType<ClipInspectorView>().Single();
        var monoButton = trackInspector.FindControl<RadioButton>("TrackMonoButton")!;
        monoButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (vm.Project.Tracks[0].Layout != TrackChannelLayout.Mono || monoButton.IsChecked != true ||
            trackInspector.FindControl<ClipMixSlider>("ClipVolumeSlider")!.IsEffectivelyVisible)
            throw new InvalidOperationException("Native track channel selector failed.");
        vm.Undo();
        if (vm.Project.Tracks[0].Layout != TrackChannelLayout.Stereo)
            throw new InvalidOperationException("Native track channel layout undo failed.");
        vm.Select(trackId, vm.Project.Tracks[0].Clips[0].Id);
        await Task.Delay(50);
        if (!window.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Open plugin interface…")))
            throw new InvalidOperationException("Grouped native editor button was not created.");
        ((GainEffectEditorViewModel)group.Effects[0]).Value = 3;
        if (!group.IsModified) throw new InvalidOperationException("Package modified state missing.");
        var moved = group.Effects[0];
        moved.IsExpanded = false;
        moved.MoveToContainer(null, 0);
        if (!ReferenceEquals(vm.Inspector.Effects[0], moved) || moved.ParentPackageId is not null || moved.IsExpanded)
            throw new InvalidOperationException("Native package editor reparenting lost its identity/state.");
        moved.MoveToContainer(group.Package.InstanceId, 0);
        if (!ReferenceEquals(group.Effects[0], moved) || moved.ParentPackageId != group.Package.InstanceId)
            throw new InvalidOperationException("Native package editor did not move back into the group.");
        using (var edit = new EffectPackageEditorWindow(vm, definition))
        {
            var pending = edit.ShowDialog<EffectPackageDefinition?>(window);
            await Task.Delay(150);
            var inspector = edit.GetVisualDescendants().OfType<ClipInspectorView>().Single();
            var draft = (ClipInspectorViewModel)inspector.DataContext!;
            var number = edit.GetVisualDescendants().OfType<EffectParameterValue>().First();
            number.Focus();
            number.Text = "4.123";
            number.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
            if (Math.Abs(((GainEffectEditorViewModel)draft.Effects[0]).EditValue - 4.123) > 0.0001)
                throw new InvalidOperationException("Native AOT exact numeric editor failed.");
            edit.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Save package")).Focus();
            number.Focus();
            number.Text = "99";
            number.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
            if (((GainEffectEditorViewModel)draft.Effects[0]).Value != 16 ||
                !inspector.FindControl<Border>("RootEffectsDivider")!.IsVisible)
                throw new InvalidOperationException("Native AOT numeric clamping/draft start divider failed.");
            if (edit.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PackageEffectsBox").BorderThickness.Left != 1)
                throw new InvalidOperationException("Native package editor effects frame is missing.");
            var addEffects = (MenuFlyout)edit.GetVisualDescendants().OfType<DropDownButton>().Single(b => b.Name == "AddPackageEffect").Flyout!;
            addEffects.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Echo")).Command!.Execute(null);
            if (draft.Effects.Count != 4 || draft.Effects[^1].Kind != EffectKind.Echo)
                throw new InvalidOperationException("Native effect menu selection did not add immediately.");
            var undo = edit.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "UndoPackageEdit");
            var redo = edit.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RedoPackageEdit");
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (draft.Effects.Count != 3 || !redo.IsEnabled) throw new InvalidOperationException("Native draft Undo failed.");
            redo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (draft.Effects.Count != 4) throw new InvalidOperationException("Native draft Redo failed.");
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var addPlugins = (MenuFlyout)edit.GetVisualDescendants().OfType<DropDownButton>().Single(b => b.Name == "AddPackagePlugin").Flyout!;
            addPlugins.Items.OfType<MenuItem>().Single(i => i.Header?.ToString()?.Contains("Vst3", StringComparison.Ordinal) == true).Command!.Execute(null);
            if (draft.Effects.Count != 4 || draft.Effects[^1].Kind != EffectKind.Plugin)
                throw new InvalidOperationException("Native plugin menu selection did not add immediately.");
            undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((GainEffectEditorViewModel)draft.Effects[0]).Value = 4;
            edit.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Save package"))
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (await pending is not { } edited || edited.Effects[0].Value != 4)
                throw new InvalidOperationException("Package draft editor failed.");
            vm.Packages.Save(edited);
        }
        if (group.Package.Effects[0].Value != 3) throw new InvalidOperationException("Library save changed an applied copy.");
        var manager = new EffectPackageManagerWindow(vm);
        manager.Show(window);
        await Task.Delay(150);
        if (manager.GetVisualDescendants().OfType<ListBox>().Single().Items.Count != 2)
            throw new InvalidOperationException("Package manager could not display the library.");
        var detailLabels = manager.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text is "Description:" or "Effects:").ToArray();
        var note = manager.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PackageNote");
        var close = manager.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Close"));
        if (detailLabels.Length != 2 || detailLabels.Any(t => t.FontWeight != Avalonia.Media.FontWeight.Bold) ||
            !ReferenceEquals(note.Parent, close.Parent) ||
            manager.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Name == "PackageDetailName"))
            throw new InvalidOperationException("Native manager headings/footer layout failed.");
        var reordered = vm.Packages.Packages[1].Id;
        vm.Packages.MoveBefore(reordered, definition.Id);
        var managerList = manager.GetVisualDescendants().OfType<ListBox>().Single();
        if (((EffectPackageDefinition)managerList.Items[0]!).Id != reordered ||
            !manager.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.StartsWith("Note: ", StringComparison.Ordinal) == true))
            throw new InvalidOperationException("Native manager layout/order refresh failed.");
        if (new EffectPackageLibrary(Path.Combine(directory, "EffectPackages")).Packages[0].Id != reordered)
            throw new InvalidOperationException("Native package order did not persist.");
        vm.Packages.Undo();
        if (((EffectPackageDefinition)managerList.Items[0]!).Id != definition.Id)
            throw new InvalidOperationException("Native manager order undo failed.");
        manager.Close();
        var projectPath = Path.Combine(directory, "packages.audionest");
        await vm.SaveAsync(projectPath);
        if (vm.ProjectPath != projectPath) throw new InvalidOperationException(vm.Status);
        vm.New();
        await vm.OpenAsync(projectPath);
        vm.Select(vm.Project.Tracks[0].Id, vm.Project.Tracks[0].Clips[0].Id);
        group = (PackageEffectEditorViewModel)vm.Inspector.Effects.Single();
        if (group.Package.Effects[0].Value != 3 || group.Package.Effects[1].Plugin?.State != spec.State)
            throw new InvalidOperationException("Applied package did not round-trip with native state.");
        vm.Packages.Delete(definition.Id);
        group.ResetToSaved();
        if (group.Package.Effects[0].Value != 2) throw new InvalidOperationException("Embedded package baseline did not reset.");
        group.Ungroup();
        if (vm.Inspector.Effects.Count != 3) throw new InvalidOperationException("Package ungroup failed.");
        vm.Undo();
        if (vm.Inspector.Effects.Count != 1) throw new InvalidOperationException("Package undo failed.");
        vm.AddEffect(EffectKind.NoiseReduction);
        await Task.Delay(100);
        var method = window.GetVisualDescendants().OfType<ComboBox>()
            .Single(c => c.DataContext is NoiseReductionEffectEditorViewModel);
        method.SelectedIndex = 1;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (vm.IsBusy) await Task.Delay(10, timeout.Token);
        if (vm.Inspector.Effects.Last().Kind != EffectKind.RNNoise || method.SelectedIndex != 1)
            throw new InvalidOperationException("Native RNNoise preparation failed: " + vm.Status);
        Console.WriteLine("RNNoise: Native AOT method selection and processing after a VST package passed.");
        vm.New(); window.Close();
        Console.WriteLine("Effect packages: Native AOT .audiopack import/export, project/native state, grouped controls/reparenting, detached editor, manager, reset, ungroup and undo passed.");
    }

    private static async Task VerifyAudioDevicesAsync(MainWindow window, MainViewModel vm, string directory)
    {
        var project = vm.Project;
        var view = window.FindControl<Menu>("EditorMenuBar")!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "View"));
        view.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Audio Diagnostics…")).Command!.Execute(null);
        var monitor = window.OwnedWindows.OfType<AudioDiagnosticsWindow>().Single();
        await Task.Delay(1100);
        var report = monitor.ReportText;
        if (report is null || !report.Contains("PLAYBACK") || report.Contains(directory) || !window.IsEnabled)
            throw new InvalidOperationException("Native AOT diagnostics report failed.");
        monitor.Close();
        Console.WriteLine("Audio diagnostics: Native AOT modeless report passed.");

        var edit = window.FindControl<Menu>("EditorMenuBar")!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Edit"));
        edit.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Input/Output Devices…")).Command!.Execute(null);
        await Task.Delay(100);
        var dialog = window.OwnedWindows.OfType<AudioDevicesWindow>().Single();
        var draft = (AudioDeviceOptionsViewModel)dialog.DataContext!;
        dialog.FindControl<ComboBox>("InputDeviceBox")!.SelectedItem = draft.Inputs[1];
        dialog.FindControl<ComboBox>("OutputDeviceBox")!.SelectedItem = draft.Outputs[1];
        dialog.FindControl<RadioButton>("OutputMonoButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        dialog.FindControl<Button>("ApplyDevicesButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(50);
        var loaded = new AudioDeviceSettingsStore(Path.Combine(directory, "Settings"));
        if (loaded.LoadError is not null || loaded.Current.Input?.Id != "smoke-input" ||
            loaded.Current.Output?.Id != "smoke-output" || !loaded.Current.MonoOutput || loaded.Current.MonoInput ||
            !ReferenceEquals(project, vm.Project) || dialog.IsVisible)
            throw new InvalidOperationException("Native AOT application audio device settings did not apply/persist independently.");
        Console.WriteLine("Audio devices: Native AOT Edit-menu dialog, selectors, settings JSON and project independence passed without physical audio.");
    }

    private sealed class PreparationBackend : IAudioBackend
    {
        public IReadOnlyList<AudioDevice> GetOutputDevices() => [new("smoke-output", "Smoke output", true)];
        public IReadOnlyList<AudioDevice> GetInputDevices() => [new("smoke-input", "Smoke input", true)];
        public DecodedAudio Decode(string path, PcmFormat targetFormat, CancellationToken cancellationToken = default) =>
            new(targetFormat, Enumerable.Range(0, 1024).Select(i => 0.1f * MathF.Sin(i / 2 * 0.04f)).ToArray());
        public IAudioOutput OpenOutput(PcmFormat format, RenderAudio render, string? deviceId = null) =>
            throw new InvalidOperationException("Native package smoke must not open an audio device.");
        public IAudioRecording StartRecording(PcmFormat format, string path, string? deviceId = null) =>
            throw new InvalidOperationException("Native package smoke must not start recording.");
        public IAudioFileEncoder OpenEncoder(string path, PcmFormat format, AudioFileFormat fileFormat) =>
            throw new NotSupportedException();
        public void Dispose() { }
    }
}
