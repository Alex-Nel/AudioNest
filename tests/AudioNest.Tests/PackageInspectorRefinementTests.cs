using System.Collections.Immutable;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Persistence;
using AudioNest.Hardware;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace AudioNest.Tests;

public sealed class PackageInspectorRefinementTests
{
    private static EffectPackageDefinition Definition(string name, params EffectSpec[] effects) =>
        new(Guid.NewGuid(), name, "A distinct description strip.", effects.ToImmutableArray());
    private static MainViewModel Create(FakeBackend backend, TempDirectory directory) =>
        new(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend), backend,
            new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
    private static async Task Setup(MainViewModel vm, TempDirectory directory, bool track)
    {
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        vm.Select(vm.Project.Tracks[0].Id, track ? null : vm.Project.Tracks[0].Clips[0].Id);
        vm.AddEffect(EffectKind.Gain);
        var first = Definition("First package", new EffectSpec(EffectKind.Gain, 2), new EffectSpec(EffectKind.HardLimiter, 0.2f));
        var second = Definition("Second package", new EffectSpec(EffectKind.Gain, 0.5f));
        vm.Packages.Save(first); vm.Packages.Save(second);
        vm.AddPackage(first); vm.AddPackage(second);
        foreach (var effect in vm.Inspector.AllEditors.Where(e => !e.IsPackage)) effect.IsExpanded = false;
    }
    private static PackageEffectEditorViewModel Group(MainViewModel vm, int index = 1) =>
        (PackageEffectEditorViewModel)vm.Inspector.Effects[index];
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    private static Border Part(Window window, ClipEffectEditorViewModel editor, string part) =>
        window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains(part) && b.DataContext == editor);
    private static Point InWindow(Control control, Window window, double x = 90, double? y = null) =>
        control.TranslatePoint(new Point(x, y ?? control.Bounds.Height / 2), window)!.Value;
    private static void Click(Window window, Control control)
    {
        var point = InWindow(control, window, control.Bounds.Width / 2);
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Layout();
    }
    private static void Drag(Window window, ClipEffectEditorViewModel source, Point drop, bool release = true)
    {
        window.MouseDown(InWindow(Part(window, source, "effectHeader"), window, y: 16), MouseButton.Left);
        window.MouseMove(drop); Layout();
        if (release) { window.MouseUp(drop, MouseButton.Left); Layout(); }
    }
    private static void Close(MainViewModel vm, Window window) { vm.New(); window.Close(); Layout(); }

    [Fact]
    public void AtomicMovesRespectBoundariesValidateScopesAndNeverNestPackages()
    {
        var leaf = new EffectSpec(EffectKind.Gain, 2);
        var group = EffectPackages.Apply(Definition("Group", new EffectSpec(EffectKind.Gain, 0.5f)));
        var other = EffectPackages.Apply(Definition("Other", new EffectSpec(EffectKind.HardLimiter, 0.2f)));
        ImmutableArray<EffectSpec> root = [leaf, group, other];
        var package = group.Package!;
        var moved = EffectChainMoves.Move(root, null, 0, leaf, package.InstanceId, 1);
        Assert.Equal(2, moved.Length);
        Assert.Same(leaf, moved[0].Package!.Effects[1]);
        Assert.Same(other, moved[1]);
        var outside = EffectChainMoves.Move(moved, package.InstanceId, 1, leaf, null, 2);
        Assert.Same(leaf, outside[2]);
        Assert.Equal(root, EffectChainMoves.Move(root, null, 1, group, other.Package!.InstanceId, 0));
        Assert.Equal(root, EffectChainMoves.Move(root, null, 0, leaf, Guid.NewGuid(), 0));
        Assert.Equal(root, EffectChainMoves.Move(root, null, 0, leaf, package.InstanceId, 10));
        Assert.Equal(root, EffectChainMoves.Move(root, null, -1, leaf, null, 0));
        Assert.Equal(root, EffectChainMoves.Move(root, null, 0, leaf with { }, null, 3));
        Assert.Equal(root, EffectChainMoves.Move(root, null, 0, leaf, null, 1));
        Assert.Same(leaf, EffectChainMoves.Move(root, null, 0, leaf, null, 3)[2]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReparentingKeepsTheSameEditorSettingsCollapseAndOneStepHistory(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, track);
        var leaf = (GainEffectEditorViewModel)vm.Inspector.Effects[0];
        var first = Group(vm); var second = Group(vm, 2);
        var original = vm.Project;
        var spec = vm.FocusedEffects[0];
        leaf.MoveToContainer(first.Package.InstanceId, 1);
        Assert.Same(leaf, first.Effects[1]);
        Assert.Equal(first.Package.InstanceId, leaf.ParentPackageId);
        Assert.False(leaf.IsExpanded);
        Assert.True(first.IsModified);
        Assert.Equal(2, vm.Inspector.Effects.Count);
        ((GainEffectEditorViewModel)leaf).Value = 4;
        Assert.Equal(4, first.Package.Effects[1].Value);
        Assert.Equal(2, first.Package.Effects[0].Value);
        vm.Undo(); // parameter edit
        vm.Undo(); Assert.Same(original, vm.Project);
        Assert.Same(leaf, vm.Inspector.Effects[0]); Assert.Null(leaf.ParentPackageId);
        vm.Redo(); Assert.Same(leaf, first.Effects[1]);
        leaf.MoveToContainer(second.Package.InstanceId, 0);
        Assert.Same(leaf, second.Effects[0]); Assert.Equal(2, first.Effects.Count);
        Assert.Same(spec, second.Package.Effects[0]);
        leaf.MoveToContainer(null, 1);
        Assert.Same(leaf, vm.Inspector.Effects[1]);
        Assert.Null(leaf.ParentPackageId);
        leaf.Remove.Execute(null);
        Assert.DoesNotContain(leaf, vm.Inspector.AllEditors);
        vm.Undo(); Assert.Same(leaf, vm.Inspector.Effects[1]);
        vm.Select(vm.Project.Tracks[0].Id, track ? vm.Project.Tracks[0].Clips[0].Id : null);
        var before = vm.Project; leaf.MoveToContainer(null, 0);
        Assert.Same(before, vm.Project);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransferKeepsIndividualBypassAndPlaybackDeviceAndCursor(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, track);
        var leaf = vm.Inspector.Effects[0];
        var group = Group(vm);
        group.Enabled = false;
        vm.StartPlayback();
        var output = backend.Output!; output.Pull(128);
        var opens = backend.OutputOpens; var stops = output.Stops; var cursor = vm.Position;
        leaf.MoveToContainer(group.Package.InstanceId, 0);
        Assert.True(leaf.Enabled);
        Assert.False(group.Enabled);
        Assert.True(vm.CanPause);
        Assert.Equal(cursor, vm.Position); Assert.Equal(opens, backend.OutputOpens); Assert.Equal(stops, output.Stops);
        leaf.MoveToContainer(null, 0);
        Assert.True(leaf.Enabled);
        leaf.Enabled = false;
        leaf.MoveToContainer(group.Package.InstanceId, 0);
        Assert.False(leaf.Enabled);
        Assert.False(group.Package.Effects[1].Bypassed);
    }

    [AvaloniaTheory]
    [InlineData(false, "into")]
    [InlineData(true, "into")]
    [InlineData(false, "out")]
    [InlineData(true, "out")]
    [InlineData(false, "between")]
    [InlineData(true, "between")]
    [InlineData(false, "reorder")]
    [InlineData(true, "reorder")]
    [InlineData(false, "collapsed")]
    [InlineData(true, "collapsed")]
    [InlineData(false, "empty")]
    [InlineData(true, "empty")]
    public async Task RealHeaderDragsMoveWithinAndBetweenRootExpandedCollapsedAndEmptyPackages(bool track, string mode)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, track);
        var first = Group(vm); var second = Group(vm, 2);
        if (mode == "collapsed") first.IsExpanded = false;
        if (mode == "empty")
            foreach (var child in first.Effects.ToArray()) child.Remove.Execute(null);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1250 };
        window.Show(); Layout();
        var source = mode is "into" or "collapsed" or "empty" ? vm.Inspector.Effects[0] : first.Effects[0];
        Point drop;
        if (mode == "out")
        {
            var point = InWindow(Part(window, first, "effectHeader"), window, y: 2);
            var inspector = window.GetVisualDescendants().OfType<ClipInspectorView>().Single();
            drop = new Point(inspector.TranslatePoint(new Point(4, 0), window)!.Value.X, point.Y);
        }
        else if (mode == "between")
        {
            var header = Part(window, second.Effects[0], "effectHeader");
            drop = InWindow(header, window, y: header.Bounds.Height - 2);
        }
        else if (mode == "reorder")
        {
            var header = Part(window, first.Effects[1], "effectHeader");
            drop = InWindow(header, window, y: header.Bounds.Height - 2);
        }
        else drop = InWindow(Part(window, first, "effectHeader"), window, y: 20);
        var before = vm.Project;
        Drag(window, source, drop, release: false);
        Assert.True(source.IsReordering);
        Assert.Same(before, vm.Project);
        Assert.True(window.GetVisualDescendants().OfType<ClipInspectorView>().Single().FindControl<Border>("EffectDropIndicator")!.IsVisible);
        var inspectorView = window.GetVisualDescendants().OfType<ClipInspectorView>().Single();
        var indicator = inspectorView.FindControl<Border>("EffectDropIndicator")!;
        var divider = mode switch
        {
            "out" => Part(window, vm.Inspector.Effects[0], "effectEndDivider"),
            "between" => Part(window, second.Effects[0], "effectEndDivider"),
            "reorder" => Part(window, first.Effects[1], "effectEndDivider"),
            "collapsed" => Part(window, first, "effectEndDivider"),
            _ => Part(window, first, "packageStartDivider")
        };
        Assert.Equal(divider.Bounds.Size, indicator.Bounds.Size);
        Assert.Equal(divider.TranslatePoint(default, inspectorView), indicator.TranslatePoint(default, inspectorView));
        window.MouseUp(drop, MouseButton.Left); Layout();
        if (mode == "out") { Assert.Same(source, vm.Inspector.Effects[1]); Assert.Null(source.ParentPackageId); }
        else if (mode == "between") { Assert.Same(source, second.Effects[1]); Assert.Equal(second.Package.InstanceId, source.ParentPackageId); }
        else if (mode is "reorder" or "collapsed") Assert.Same(source, first.Effects[^1]);
        else Assert.Same(source, first.Effects[0]);
        if (mode == "collapsed") Assert.False(first.IsExpanded);
        Assert.False(source.IsExpanded);
        vm.Undo(); Assert.Same(before, vm.Project);
        vm.Redo();
        Assert.Contains(source, vm.Inspector.AllEditors);
        Close(vm, window);
    }

    [AvaloniaTheory]
    [InlineData("escape")]
    [InlineData("outside")]
    [InlineData("selection")]
    [InlineData("change")]
    public async Task CancelledOrStaleReparentingNeverPublishesAMove(string reason)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false);
        var source = vm.Inspector.Effects[0]; var group = Group(vm);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1200 };
        window.Show(); Layout();
        var drop = InWindow(Part(window, group, "effectHeader"), window, y: 20);
        var before = vm.Project;
        Drag(window, source, drop, release: false);
        Assert.Contains("dropTarget", Part(window, group, "effectContainer").Classes);
        if (reason == "escape") window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        else if (reason == "selection") vm.Select(vm.Project.Tracks[0].Id, null);
        else if (reason == "change") { source.Enabled = false; before = vm.Project; }
        else drop = new Point(0, 0);
        window.MouseUp(drop, MouseButton.Left); Layout();
        Assert.Same(before, vm.Project);
        Assert.False(source.IsReordering);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("dropTarget"));
        Close(vm, window);
    }

    [AvaloniaTheory]
    [InlineData(false, 200)]
    [InlineData(true, 310)]
    [InlineData(false, 520)]
    [InlineData(true, 200)]
    public async Task HeaderToggleLayoutBoxAndDescriptionStripWorkWhileCollapsedAndNeverStartADrag(bool dark, int width)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false); vm.IsDarkMode = dark;
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1200 };
        window.Show(); Layout();
        window.FindControl<Grid>("EditorBody")!.ColumnDefinitions[2].Width = new GridLength(width); Layout();
        var group = Group(vm);
        var container = Part(window, group, "effectContainer");
        var header = Part(window, group, "effectHeader");
        var description = Part(window, group, "packageDescription");
        Assert.True(container.BorderThickness.Left > container.BorderThickness.Right);
        var regular = Part(window, vm.Inspector.Effects[0], "effectHeader");
        Assert.Equal(InWindow(regular, window, regular.Padding.Left, 0).X,
            InWindow(header, window, header.Padding.Left, 0).X, 3);
        Assert.True(InWindow(description, window, 0, 0).Y >= InWindow(header, window, 0, header.Bounds.Height).Y);
        Assert.Equal(11, description.GetVisualDescendants().OfType<TextBlock>().Single().FontSize);
        foreach (var editor in new[] { vm.Inspector.Effects[0], group, group.Effects[0] })
        {
            var heading = Part(window, editor, "effectHeader");
            var arrow = heading.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Classes.Contains("effectExpand"));
            var enabled = heading.GetVisualDescendants().OfType<CheckBox>().Single();
            var name = heading.GetVisualDescendants().OfType<TextBlock>().Single(b => b.Classes.Contains("effectName"));
            var arrowRight = InWindow(arrow, window, arrow.Bounds.Width, 0).X;
            var toggleLeft = InWindow(enabled, window, 0, 0).X;
            var toggleRight = InWindow(enabled, window, enabled.Bounds.Width, 0).X;
            Assert.True(arrowRight <= toggleLeft);
            Assert.True(toggleRight <= InWindow(name, window, 0, 0).X);
            Assert.True(enabled.Bounds.Height >= 32);
            editor.IsExpanded = false; Layout();
            Assert.True(enabled.IsEffectivelyVisible);
            var before = vm.Project;
            Click(window, enabled);
            Assert.False(editor.Enabled);
            Assert.False(editor.IsReordering);
            vm.Undo(); Assert.Same(before, vm.Project);
            editor.IsExpanded = true; Layout();
        }
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "↑") ||
            Equals(b.Content, "↓") || Equals(b.Content, "Add effect to package…"));
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts"); Directory.CreateDirectory(artifacts);
        using (var frame = window.CaptureRenderedFrame()) frame!.Save(Path.Combine(artifacts, $"package-box-{dark}-{width}.png"), PngOptions.Default);
        Close(vm, window);
    }

    [Fact]
    public void AudioPackExportsAndLegacyImportsUseTheSamePortableSchema()
    {
        using var directory = new TempDirectory();
        var library = new EffectPackageLibrary(Path.Combine(directory.Path, "library"));
        var saved = Definition("Portable", new EffectSpec(EffectKind.Gain, 2)); library.Save(saved);
        Assert.Equal(".audiopack", EffectPackageLibrary.FileExtension);
        var path = Path.Combine(directory.Path, "test" + EffectPackageLibrary.FileExtension);
        library.Export(saved.Id, path);
        Assert.Equal(saved.Effects.ToArray(), EffectPackageLibrary.Read(path).Single().Effects.ToArray());
        var legacy = Path.Combine(directory.Path, "legacy.audionest-effects");
        File.Copy(path, legacy); library.Import(legacy);
        Assert.Equal(2, library.Packages.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedTransferPreparationLeavesBothContainersAndHistoryUntouched(bool track)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend
        {
            DecodeAudio = (_, format) => new DecodedAudio(format, Enumerable.Repeat(float.MaxValue, 1000).ToArray())
        };
        using var vm = Create(backend, directory);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        vm.Select(vm.Project.Tracks[0].Id, track ? null : vm.Project.Tracks[0].Clips[0].Id);
        var definition = Definition("Normalize", new EffectSpec(EffectKind.Normalizer, 0.5f));
        vm.Packages.Save(definition); vm.AddPackage(definition); vm.AddEffect(EffectKind.Gain);
        var gain = (GainEffectEditorViewModel)vm.Inspector.Effects[1]; gain.Value = 16;
        var group = (PackageEffectEditorViewModel)vm.Inspector.Effects[0];
        var before = vm.Project;
        gain.MoveToContainer(group.Package.InstanceId, 0);
        Assert.Same(before, vm.Project);
        Assert.Null(gain.ParentPackageId);
        Assert.Single(group.Effects);
        Assert.StartsWith("Error:", vm.Status);
        vm.Undo(); Assert.Equal(1, gain.Value);
    }

    [AvaloniaFact]
    public async Task DraggingAWholePackageOverAnotherPackageNeverNestsIt()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false);
        var first = Group(vm); var second = Group(vm, 2);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1250 };
        window.Show(); Layout();
        var drop = InWindow(Part(window, second.Effects[0], "effectHeader"), window);
        Drag(window, first, drop);
        Assert.Equal(3, vm.Inspector.Effects.Count);
        Assert.Same(first, vm.Inspector.Effects[2]);
        Assert.Null(first.ParentPackageId);
        Assert.All(second.Package.Effects, e => Assert.NotEqual(EffectKind.Package, e.Kind));
        Close(vm, window);
    }

    [Fact]
    public async Task MovingAPreviewedChildCancelsItsPendingAdjustmentBeforeReparenting()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 };
        using var vm = Create(backend, directory);
        await Setup(vm, directory, false);
        var first = Group(vm); var second = Group(vm, 2);
        var gain = (GainEffectEditorViewModel)first.Effects[0];
        gain.BeginAdjustment(); gain.Value = 5;
        gain.MoveToContainer(second.Package.InstanceId, 0);
        gain.EndAdjustment();
        Assert.Same(gain, second.Effects[0]);
        Assert.Equal(2, gain.Value);
        Assert.Equal(0.5f, second.Package.Effects[1].Value);
        vm.Undo(); Assert.Same(gain, first.Effects[0]);
    }
}
