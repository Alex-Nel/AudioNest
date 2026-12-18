using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Persistence;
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

public sealed class PackageEditorRefinementTests
{
    private static MainViewModel Create(FakeBackend backend, TempDirectory directory) =>
        new(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend), backend,
            new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
    private static EffectPackageDefinition Definition() => new(Guid.NewGuid(), "Draft", "A package description.", [BuiltInEffects.Create(EffectKind.Gain)]);
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
    private static Button Button(Window window, string label) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, label));
    private static Point At(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
    private static void Click(Window window, Control control)
    {
        var point = At(control, window);
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Layout();
    }
    private static MenuFlyout Open(Window window, string name)
    {
        var button = Named<DropDownButton>(window, name);
        Click(window, button);
        return Assert.IsType<MenuFlyout>(button.Flyout);
    }
    private static ClipInspectorViewModel Draft(Window window) =>
        (ClipInspectorViewModel)window.GetVisualDescendants().OfType<ClipInspectorView>().Single().DataContext!;
    private static Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    [AvaloniaTheory]
    [InlineData(false, 400)]
    [InlineData(true, 400)]
    [InlineData(false, 900)]
    [InlineData(true, 560)]
    public void EditorMatchesInspectorThemeFramesEffectsAndAlignsActions(bool dark, int width)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        vm.IsDarkMode = dark;
        var owner = new MainWindow(vm) { WindowState = WindowState.Normal }; owner.Show(); Layout();
        using var editor = new EffectPackageEditorWindow(vm, Definition()) { Width = width };
        editor.Show(owner); Layout();
        Assert.Equal(ColorOf(Named<Border>(owner, "Inspector").Background), ColorOf(editor.Background));
        var box = Named<Border>(editor, "PackageEffectsBox");
        var inspector = Assert.IsType<ClipInspectorView>(box.Child);
        Assert.Equal(new Thickness(1), box.BorderThickness);
        Assert.True(inspector.Bounds.Height > 0);
        var add = Named<DropDownButton>(editor, "AddPackageEffect");
        var plugins = Named<DropDownButton>(editor, "AddPackagePlugin");
        var undo = Named<Button>(editor, "UndoPackageEdit");
        var redo = Named<Button>(editor, "RedoPackageEdit");
        var save = Named<Button>(editor, "SavePackageEdits");
        var cancel = Button(editor, "Cancel");
        var footer = Named<Grid>(editor, "PackageEditorFooter");
        Assert.Equal(ColorOf(Button(owner, "Fit").Background), ColorOf(save.Background));
        Assert.Equal(ColorOf(save.Background), ColorOf(add.Background));
        Assert.Equal(ColorOf(save.Background), ColorOf(plugins.Background));
        Assert.Equal(At(add, editor).Y, At(plugins, editor).Y, 2);
        Assert.True(At(add, editor).Y > At(Named<TextBox>(editor, "PackageDescription"), editor).Y);
        Assert.True(At(add, editor).Y < At(box, editor).Y);
        Assert.True(At(undo, editor).Y > At(box, editor).Y);
        Assert.Equal(At(undo, editor).Y, At(save, editor).Y, 2);
        Assert.Equal(At(redo, editor).Y, At(cancel, editor).Y, 2);
        Assert.Equal(0, undo.TranslatePoint(default, footer)!.Value.X, 2);
        Assert.Equal(footer.Bounds.Width, save.TranslatePoint(new Point(save.Bounds.Width, 0), footer)!.Value.X, 2);
        Assert.True(At(redo, editor).X < At(cancel, editor).X);
        Assert.Empty(editor.GetVisualDescendants().OfType<ComboBox>());
        Assert.False(undo.IsEnabled); Assert.False(redo.IsEnabled);
        Assert.False(Named<TextBlock>(editor, "PackageEditorError").IsVisible);
        // Dynamic resources track later application theme changes too.
        vm.IsDarkMode = !dark; Layout();
        Assert.Equal(ColorOf(Named<Border>(owner, "Inspector").Background), ColorOf(editor.Background));
        vm.IsDarkMode = dark; Layout();
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts"); Directory.CreateDirectory(artifacts);
        using (var frame = editor.CaptureRenderedFrame()) frame!.Save(Path.Combine(artifacts, $"package-editor-{dark}-{width}.png"), PngOptions.Default);
        editor.Close(); owner.Close(); Layout();
    }

    [AvaloniaFact]
    public void EffectMenuSelectionAddsImmediatelyAndFooterHistoryNeverTouchesTheMainProject()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        var definition = Definition(); vm.Packages.Save(definition);
        var before = vm.Project; var revision = vm.Packages.Revision;
        using var editor = new EffectPackageEditorWindow(vm, definition); editor.Show(); Layout();
        foreach (var kind in BuiltInEffects.Available)
        {
            var menu = Open(editor, "AddPackageEffect");
            Assert.Equal(BuiltInEffects.Available.Select(BuiltInEffects.Name), menu.Items.OfType<MenuItem>().Select(i => i.Header));
            var item = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, BuiltInEffects.Name(kind)));
            var count = Draft(editor).Effects.Count;
            item.Focus();
            editor.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null); Layout();
            Assert.Equal(count + 1, Draft(editor).Effects.Count);
            Assert.Equal(kind, Draft(editor).Effects[^1].Kind);
            Assert.True(Button(editor, "Undo").IsEnabled);
            Click(editor, Button(editor, "Undo"));
            Assert.Equal(count, Draft(editor).Effects.Count);
            Assert.True(Button(editor, "Redo").IsEnabled);
            Click(editor, Button(editor, "Redo"));
            Assert.Equal(count + 1, Draft(editor).Effects.Count);
        }
        Assert.Same(before, vm.Project);
        Assert.Equal(revision, vm.Packages.Revision);
        Click(editor, Button(editor, "Cancel"));
        Assert.False(editor.IsVisible);
    }

    [AvaloniaFact]
    public void PluginMenuRefreshesAvailabilityAndAStaleChoiceCannotLoadADisabledPlugin()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        using var editor = new EffectPackageEditorWindow(vm, Definition()); editor.Show(); Layout();
        var empty = Open(editor, "AddPackagePlugin");
        Assert.False(Assert.Single(empty.Items.OfType<MenuItem>()).IsEnabled);
        empty.Hide(); Layout();
        var path = Path.Combine(directory.Path, "not-a-real-plugin.vst3"); File.WriteAllText(path, "Not executable.");
        vm.Plugins.Merge([new PluginDescription
        {
            Path = path, ClassId = "menu-only", Name = "Menu Plugin", Vendor = "Tests",
            Format = PluginFormat.Vst3, Status = PluginStatus.Ok, InputChannels = 2, OutputChannels = 2
        }]);
        var available = Open(editor, "AddPackagePlugin");
        var item = Assert.Single(available.Items.OfType<MenuItem>());
        Assert.Contains("Menu Plugin", item.Header!.ToString());
        Assert.True(item.Command!.CanExecute(null));
        available.Hide(); Layout();
        vm.Plugins.SetEnabled(vm.Plugins.Entries.Single(), false);
        var before = Draft(editor).Effects.Count;
        Assert.False(item.Command.CanExecute(null));
        item.Command.Execute(null);
        Assert.Equal(before, Draft(editor).Effects.Count);
        var disabled = Open(editor, "AddPackagePlugin");
        Assert.False(Assert.Single(disabled.Items.OfType<MenuItem>()).IsEnabled);
        disabled.Hide(); Layout();
        editor.Close(); Layout();
    }

    [AvaloniaFact]
    public async Task SaveReturnsDraftChangesAndCancelReturnsNothingWithoutPublishingTheLibrary()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        var definition = Definition(); vm.Packages.Save(definition);
        var revision = vm.Packages.Revision;
        var owner = new Window(); owner.Show(); Layout();
        using (var editor = new EffectPackageEditorWindow(vm, definition))
        {
            var result = editor.ShowDialog<EffectPackageDefinition?>(owner); Layout();
            Named<TextBox>(editor, "PackageName").Text = "Renamed";
            var menu = Open(editor, "AddPackageEffect");
            menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Echo")).Command!.Execute(null);
            menu.Hide(); Layout();
            Click(editor, Button(editor, "Save package"));
            var saved = Assert.IsType<EffectPackageDefinition>(await result);
            Assert.Equal("Renamed", saved.Name); Assert.Equal(2, saved.Effects.Length);
        }
        using (var editor = new EffectPackageEditorWindow(vm, definition))
        {
            var result = editor.ShowDialog<EffectPackageDefinition?>(owner); Layout();
            ((GainEffectEditorViewModel)Draft(editor).Effects[0]).Value = 3;
            Click(editor, Button(editor, "Cancel"));
            Assert.Null(await result);
        }
        Assert.Equal(revision, vm.Packages.Revision);
        Assert.Equal(definition.Name, vm.Packages.Find(definition.Id)!.Name);
        owner.Close(); Layout();
    }

    [AvaloniaFact]
    public void EscapeClosesTheAddMenuWithoutClosingOrChangingTheDraft()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        using var editor = new EffectPackageEditorWindow(vm, Definition()); editor.Show(); Layout();
        var menu = Open(editor, "AddPackageEffect");
        menu.Items.OfType<MenuItem>().First().Focus();
        editor.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null); Layout();
        Assert.True(editor.IsVisible);
        Assert.Single(Draft(editor).Effects);
        Assert.False(Button(editor, "Undo").IsEnabled);
        editor.Close(); Layout();
    }

    [AvaloniaFact]
    public async Task SaveValidationErrorRemainsVisibleAboveTheFooterUntilCorrected()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        var owner = new Window(); owner.Show(); Layout();
        using var editor = new EffectPackageEditorWindow(vm, Definition());
        var result = editor.ShowDialog<EffectPackageDefinition?>(owner); Layout();
        Named<TextBox>(editor, "PackageName").Text = "";
        Click(editor, Button(editor, "Save package"));
        var error = Named<TextBlock>(editor, "PackageEditorError");
        Assert.True(editor.IsVisible); Assert.True(error.IsVisible);
        Assert.False(string.IsNullOrWhiteSpace(error.Text));
        Assert.True(At(error, editor).Y < At(Named<Grid>(editor, "PackageEditorFooter"), editor).Y);
        Named<TextBox>(editor, "PackageName").Text = "Corrected";
        Click(editor, Button(editor, "Save package"));
        Assert.Equal("Corrected", (await result)!.Name);
        owner.Close(); Layout();
    }
}
