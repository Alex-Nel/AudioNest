using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Persistence;
using AudioNest.Plugins;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PluginUI.Host;
using PluginUI.Host.Catalog;
using Xunit;

namespace AudioNest.Tests;

public sealed class DialogThemeAndPluginManagerTests
{
    private static MainViewModel Create(FakeBackend backend, TempDirectory directory) =>
        new(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend), backend,
            new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
    private static Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
    private static void AssertDialogColor(Window window, bool dark) =>
        Assert.Equal(Color.Parse(dark ? "#292A2D" : "#FFFFFF"), ColorOf(window.Background));
    private static Point At(Control control, Window window, double? y = null) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, y ?? control.Bounds.Height / 2), window)!.Value;
    private static void Click(Window window, string text)
    {
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, text));
        var point = At(button, window);
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Layout();
    }
    private static void Menu(MainWindow owner, string section, string label)
    {
        var menu = owner.FindControl<Menu>("EditorMenuBar")!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, section));
        menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, label)).Command!.Execute(null);
        Layout();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AllAppDialogsUseSharedBackgroundAndFollowThemeChangesWithoutChangingMainSurface(bool dark)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        vm.IsDarkMode = dark;
        var owner = new MainWindow(vm) { WindowState = WindowState.Normal }; owner.Show(); Layout();
        var mainColor = ColorOf(owner.Background);
        Window[] dialogs =
        [
            new PluginManagerWindow(vm.Plugins),
            new SampleRateWindow(48000),
            new ExportOptionsWindow(false),
            new SaveEffectPackageWindow([BuiltInEffects.Create(EffectKind.Gain)]),
            new EffectPackageManagerWindow(vm),
            new Window { Title = "Generic confirmation", Width = 320, Height = 160 }
        ];
        foreach (var dialog in dialogs)
        {
            dialog.Show(owner); Layout();
            AssertDialogColor(dialog, dark);
            vm.IsDarkMode = !dark; Layout();
            AssertDialogColor(dialog, !dark);
            vm.IsDarkMode = dark; Layout();
            AssertDialogColor(dialog, dark);
            dialog.Close(); Layout();
        }
        // The explicitly themed editor remains an inspector panel in both modes.
        using (var editor = new EffectPackageEditorWindow(vm, new EffectPackageDefinition(Guid.NewGuid(), "Theme", "", [])))
        {
            editor.Show(owner); Layout();
            Assert.Equal(ColorOf(owner.FindControl<Border>("Inspector")!.Background), ColorOf(editor.Background));
            editor.Close(); Layout();
        }
        Assert.Equal(mainColor, ColorOf(owner.Background));
        foreach (var title in new[] { "Keyboard shortcuts", "About AudioNest" })
        {
            Menu(owner, "Help", title);
            var dialog = Assert.Single(owner.OwnedWindows);
            Assert.Equal(title, dialog.Title);
            AssertDialogColor(dialog, dark);
            Click(dialog, "Close");
        }
        owner.Close(); Layout();
    }

    [AvaloniaFact]
    public void FileShortcutsAreHandledImmediatelyAndCannotStackDialogs()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        vm.AddTrack();
        var owner = new MainWindow(vm);
        owner.Show();
        Layout();

        void Open()
        {
            var key = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.O, KeyModifiers = KeyModifiers.Control };
            owner.RaiseEvent(key);
            Assert.True(key.Handled);
        }

        try
        {
            Open();
            var confirmation = Assert.Single(owner.OwnedWindows);
            Open();
            Assert.Same(confirmation, Assert.Single(owner.OwnedWindows));
            confirmation.Close(false);
            Layout();
            Open();
            Assert.Single(owner.OwnedWindows);
        }
        finally
        {
            foreach (var dialog in owner.OwnedWindows.ToArray()) dialog.Close(false);
            vm.New();
            owner.Close();
            Layout();
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActualConfirmationAndOverwriteDialogsInheritTheSameBackground(bool dark)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        vm.IsDarkMode = dark;
        var owner = new MainWindow(vm) { WindowState = WindowState.Normal }; owner.Show(); Layout();
        vm.Packages.Save(new EffectPackageDefinition(Guid.NewGuid(), "Theme confirmation", "", [BuiltInEffects.Create(EffectKind.Gain)]));
        var manager = new EffectPackageManagerWindow(vm); manager.Show(owner); Layout();
        Click(manager, "Delete");
        var confirm = Assert.Single(manager.OwnedWindows);
        AssertDialogColor(confirm, dark);
        Click(confirm, "Cancel");
        Assert.Single(vm.Packages.Packages);
        manager.Close(); Layout();
        var path = Path.Combine(directory.Path, "existing.mp3"); File.WriteAllText(path, "Do not overwrite.");
        var export = new ExportOptionsWindow(true); export.Show(owner); Layout();
        export.FindControl<TextBox>("OutputPathBox")!.Text = path; Layout();
        Click(export, "Export");
        confirm = Assert.Single(export.OwnedWindows);
        Assert.Equal("Replace existing file?", confirm.Title);
        AssertDialogColor(confirm, dark);
        Click(confirm, "Cancel");
        Assert.Equal("Do not overwrite.", File.ReadAllText(path));
        Click(export, "Cancel");
        owner.Close(); Layout();
    }

    private static PluginDescription Registration(TempDirectory directory, string id, string name, bool exists = true,
        bool instrument = false, PluginStatus status = PluginStatus.Ok)
    {
        var path = Path.Combine(directory.Path, id + ".vst3");
        if (exists) File.WriteAllText(path, "UI-only registry entry, never loaded.");
        return new PluginDescription
        {
            Path = path,
            ClassId = id,
            Name = name,
            Vendor = "A vendor with a long display name",
            Format = PluginFormat.Vst3,
            Status = status,
            Error = status == PluginStatus.Failed ? "The specified module could not be found." : null,
            InputChannels = 2,
            OutputChannels = 2,
            Category = instrument ? "Instrument" : "Effect"
        };
    }
    private static Border[] Rows(Window manager) =>
        manager.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("pluginListRow")).ToArray();
    private static string RowStatus(Border row) =>
        row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("pluginStatus")).Text!;

    [AvaloniaTheory]
    [InlineData(false, 620)]
    [InlineData(true, 850)]
    [InlineData(false, 1100)]
    public void PluginRowsHaveAFrameStatusColumnsAndReservedLocationSpace(bool dark, int width)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        vm.IsDarkMode = dark;
        var owner = new MainWindow(vm) { WindowState = WindowState.Normal }; owner.Show(); Layout();
        vm.Plugins.Merge([
            Registration(directory, "enabled", "A very long plugin identity that should wrap without colliding with the status column"),
            Registration(directory, "disabled", "B disabled"),
            Registration(directory, "missing", "C missing", exists: false),
            Registration(directory, "unsupported", "D instrument", instrument: true),
            Registration(directory, "failed", "E failed scan", status: PluginStatus.Failed)
        ]);
        vm.Plugins.SetEnabled(vm.Plugins.Entries.Single(e => e.Description.ClassId == "disabled"), false);
        var before = vm.Project;
        var manager = new PluginManagerWindow(vm.Plugins) { Width = width }; manager.Show(owner); Layout();
        AssertDialogColor(manager, dark);
        var list = Named<ListBox>(manager, "PluginList");
        var frame = Named<Border>(manager, "PluginListBox");
        var details = Named<TextBlock>(manager, "PluginManagerDetails");
        var status = Named<TextBlock>(manager, "PluginManagerStatus");
        var note = Named<TextBlock>(manager, "PluginManagerNote");
        var close = manager.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Close"));
        var buttons = Assert.IsType<StackPanel>(close.Parent);
        Assert.Equal(Avalonia.Layout.HorizontalAlignment.Right, buttons.HorizontalAlignment);
        Assert.Equal(frame.TranslatePoint(new Point(frame.Bounds.Width, 0), manager)!.Value.X,
            close.TranslatePoint(new Point(close.Bounds.Width, 0), manager)!.Value.X, 2);
        Assert.Equal(new Thickness(1), frame.BorderThickness);
        Assert.Same(list, frame.Child);
        Assert.True(details.IsVisible);
        Assert.Equal("", details.Text);
        Assert.InRange(details.Bounds.Height, 36, double.MaxValue);
        Assert.Equal(8, At(details, manager, 0).Y - At(frame, manager, frame.Bounds.Height).Y, 2);
        var unselectedListHeight = frame.Bounds.Height;
        Assert.True(At(note, manager).Y > At(status, manager).Y);
        Assert.DoesNotContain(manager.GetVisualDescendants().OfType<TextBlock>(), t =>
            t.Text?.Contains("Scans run in separate processes", StringComparison.Ordinal) == true);
        var rows = Rows(manager);
        Assert.Equal(5, rows.Length);
        Assert.Equal(new[] { "Enabled", "Disabled", "Missing file", "Unsupported", "Scan failed" }, rows.Select(RowStatus));
        double? columnX = null;
        foreach (var row in rows)
        {
            Assert.Equal(1, row.BorderThickness.Bottom);
            var identity = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("pluginIdentity"));
            var rowStatus = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("pluginStatus"));
            var left = rowStatus.TranslatePoint(default, manager)!.Value.X;
            columnX ??= left;
            Assert.Equal(columnX.Value, left, 2);
            Assert.True(identity.TranslatePoint(new Point(identity.Bounds.Width, 0), manager)!.Value.X <= left - 11);
            Assert.DoesNotContain("—", identity.Text);
        }
        list.SelectedIndex = 0; Layout();
        Assert.True(details.IsVisible);
        Assert.Equal(vm.Plugins.Entries.Single(e => e.Description.ClassId == "enabled").Description.Path, details.Text);
        Assert.Equal(unselectedListHeight - Math.Max(0, details.Bounds.Height - 36), frame.Bounds.Height, 2);
        Click(manager, "Disable");
        Assert.Equal("Disabled", RowStatus(Rows(manager)[0]));
        Assert.Equal(vm.Plugins.Entries.Single(e => e.Description.ClassId == "enabled").Description.Path, details.Text);
        Assert.Equal("enabled", ((PluginRegistration)list.SelectedItem!).Description.ClassId);
        Click(manager, "Enable");
        Assert.Equal("Enabled", RowStatus(Rows(manager)[0]));
        Assert.Equal(vm.Plugins.Entries.Single(e => e.Description.ClassId == "enabled").Description.Path, details.Text);
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts"); Directory.CreateDirectory(artifacts);
        using (var image = manager.CaptureRenderedFrame()) image!.Save(Path.Combine(artifacts, $"plugin-manager-refined-{dark}-{width}.png"), PngOptions.Default);
        foreach (var index in new[] { 1, 2 })
        {
            list.SelectedIndex = index; Layout();
            Assert.Equal(((PluginRegistration)list.SelectedItem!).Description.Path, details.Text);
        }
        list.SelectedIndex = 4; Layout();
        Assert.Contains(vm.Plugins.Entries.Single(e => e.Description.ClassId == "failed").Description.Path, details.Text);
        Assert.Contains("Scanner detail:", details.Text);
        Assert.Contains("Scan failed", RowStatus(Rows(manager)[4]));
        using (var image = manager.CaptureRenderedFrame()) image!.Save(Path.Combine(artifacts, $"plugin-manager-diagnostics-{dark}-{width}.png"), PngOptions.Default);
        list.SelectedIndex = 0; Layout();
        Click(manager, "Remove");
        Assert.Equal(4, list.Items.Count);
        Assert.True(File.Exists(Path.Combine(directory.Path, "enabled.vst3")));
        Assert.True(details.IsVisible);
        Assert.Equal("", details.Text);
        Assert.Equal(unselectedListHeight, frame.Bounds.Height, 2);
        Assert.Same(before, vm.Project);
        manager.Close(); owner.Close(); Layout();
    }

    [AvaloniaFact]
    public void ParallelSettingsFollowSelectionWithoutDisablingTheEffect()
    {
        using var directory = new TempDirectory();
        var registry = new PluginRegistry(directory.Path);
        registry.Merge([Registration(directory, "a", "A"), Registration(directory, "b", "B")]);
        var manager = new PluginManagerWindow(registry);
        manager.Show(); Layout();
        try
        {
            var global = Named<CheckBox>(manager, "ParallelVst");
            var mode = Named<ComboBox>(manager, "ParallelMode");
            var list = Named<ListBox>(manager, "PluginList");
            var test = manager.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Test compatibility"));
            Assert.False(mode.IsEnabled);
            Assert.False(test.IsEnabled);
            Assert.Equal(PluginRegistry.ParallelSupported, global.IsEnabled);
            if (!global.IsEnabled) return;
            list.SelectedIndex = 0; Layout();
            Assert.True(test.IsEnabled);
            mode.SelectedItem = PluginParallelMode.Enabled; Layout();
            Assert.False(test.IsEnabled);
            Assert.Contains("crash", Named<TextBlock>(manager, "ParallelHint").Text);
            list.SelectedIndex = 1; Layout();
            Assert.Equal(PluginParallelMode.Automatic, mode.SelectedItem);
            mode.SelectedItem = PluginParallelMode.Disabled; Layout();
            global.IsChecked = false; Layout();
            Assert.False(mode.IsEnabled);
            var saved = new PluginRegistry(directory.Path);
            Assert.False(saved.ParallelEnabled);
            Assert.Equal([PluginParallelMode.Enabled, PluginParallelMode.Disabled],
                saved.EnabledEffects.Select(e => e.ParallelMode));
        }
        finally { manager.Close(); Layout(); }
    }

    [AvaloniaFact]
    public void EmptyPluginManagerKeepsTheFramedListAndReservedLocationArea()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        var manager = new PluginManagerWindow(vm.Plugins); manager.Show(); Layout();
        var list = Named<ListBox>(manager, "PluginList");
        var status = Named<TextBlock>(manager, "PluginManagerStatus");
        var details = Named<TextBlock>(manager, "PluginManagerDetails");
        var frame = Named<Border>(manager, "PluginListBox");
        Assert.Empty(list.Items);
        Assert.True(details.IsVisible);
        Assert.Equal("", details.Text);
        Assert.Equal(new Thickness(1), frame.BorderThickness);
        Assert.Equal(36, details.Bounds.Height, 2);
        Assert.False(manager.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Remove")).IsEnabled);
        Assert.Equal(8, At(details, manager, 0).Y - At(frame, manager, frame.Bounds.Height).Y, 2);
        Assert.True(At(status, manager, 0).Y >= At(details, manager, details.Bounds.Height).Y);
        Assert.Contains("Plugins stay in their installed locations.", Named<TextBlock>(manager, "PluginManagerNote").Text);
        manager.Close(); Layout();
    }
}
