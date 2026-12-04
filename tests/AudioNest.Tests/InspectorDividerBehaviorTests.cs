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
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AudioNest.Tests;

public sealed class InspectorDividerBehaviorTests
{
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    private static Border Part(Window window, object editor, string part) =>
        window.GetVisualDescendants().OfType<Border>().Single(b => b.DataContext == editor && b.Classes.Contains(part));
    private static Point At(Control control, Window window, double x = 70) =>
        control.TranslatePoint(new Point(x, control.Bounds.Height / 2), window)!.Value;

    [AvaloniaTheory]
    [InlineData("root-middle")]
    [InlineData("package-start")]
    [InlineData("package-middle")]
    [InlineData("package-end")]
    [InlineData("out")]
    [InlineData("empty")]
    public async Task DroppingOnTheDividerHighlightsItsExactBoundsAndCommitsTheMatchingBoundary(string mode)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 4800 };
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend),
            backend, new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        vm.Select(vm.Project.Tracks[0].Id, vm.Project.Tracks[0].Clips[0].Id);
        vm.AddEffect(EffectKind.Gain);
        var definition = new EffectPackageDefinition(Guid.NewGuid(), "Package", "Description",
            [BuiltInEffects.Create(EffectKind.Gain), BuiltInEffects.Create(EffectKind.HardLimiter)]);
        vm.Packages.Save(definition); vm.AddPackage(definition); vm.AddEffect(EffectKind.Gain);
        var group = (PackageEffectEditorViewModel)vm.Inspector.Effects[1];
        if (mode == "empty")
            foreach (var child in group.Effects.ToArray()) child.Remove.Execute(null);
        foreach (var editor in vm.Inspector.AllEditors.Where(e => !e.IsPackage)) editor.IsExpanded = false;
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1200 };
        window.Show(); Layout();
        var inspector = window.GetVisualDescendants().OfType<ClipInspectorView>().Single();
        var source = mode == "root-middle" ? vm.Inspector.Effects[2] : mode == "out" ? group.Effects[0] : vm.Inspector.Effects[0];
        var divider = mode switch
        {
            "root-middle" => Part(window, vm.Inspector.Effects[0], "effectEndDivider"),
            "package-middle" => Part(window, group.Effects[0], "effectEndDivider"),
            "package-end" => Part(window, group.Effects[1], "effectEndDivider"),
            "out" => Part(window, group, "effectEndDivider"),
            _ => Part(window, group, "packageStartDivider")
        };
        var before = vm.Project;
        var drop = At(divider, window);
        window.MouseDown(At(Part(window, source, "effectHeader"), window), MouseButton.Left);
        window.MouseMove(drop); Layout();
        var indicator = inspector.FindControl<Border>("EffectDropIndicator")!;
        Assert.True(indicator.IsVisible);
        Assert.Equal(divider.Bounds.Size, indicator.Bounds.Size);
        Assert.Equal(divider.TranslatePoint(default, inspector), indicator.TranslatePoint(default, inspector));
        Assert.Same(before, vm.Project);
        window.MouseUp(drop, MouseButton.Left); Layout();
        Assert.False(indicator.IsVisible);
        if (mode == "root-middle") Assert.Same(source, vm.Inspector.Effects[1]);
        else if (mode == "out") { Assert.Same(source, vm.Inspector.Effects[2]); Assert.Null(source.ParentPackageId); }
        else
        {
            var index = mode == "package-middle" ? 1 : mode == "package-end" ? 2 : 0;
            Assert.Same(source, group.Effects[index]);
        }
        vm.Undo(); Assert.Same(before, vm.Project);
        vm.New(); window.Close(); Layout();
    }
}
