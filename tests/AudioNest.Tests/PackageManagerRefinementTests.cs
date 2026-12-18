using System.Collections.Immutable;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Persistence;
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

public sealed class PackageManagerRefinementTests
{
    private static EffectPackageDefinition Definition(string name) =>
        new(Guid.NewGuid(), name, "Description of " + name, ImmutableArray.Create(new EffectSpec(EffectKind.Gain, 2)));
    private static MainViewModel Create(FakeBackend backend, TempDirectory directory) =>
        new(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend), backend,
            new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
    private static Button Button(Window window, string text) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, text));
    private static Point At(Control control, Window window, double x = 40, double? y = null) =>
        control.TranslatePoint(new Point(x, y ?? control.Bounds.Height / 2), window)!.Value;
    private static ListBoxItem Item(Window window, Guid id) =>
        window.GetVisualDescendants().OfType<ListBoxItem>().Single(r => r.DataContext is EffectPackageDefinition p && p.Id == id);
    private static void Drag(Window window, Control source, Point drop, bool release = true)
    {
        window.MouseDown(At(source, window, Math.Min(40, source.Bounds.Width / 2)), MouseButton.Left);
        window.MouseMove(drop); Layout();
        if (release) { window.MouseUp(drop, MouseButton.Left); Layout(); }
    }

    [Fact]
    public void LibraryReorderingIsPersistedOneStepHistoryAndRejectsInvalidOrNoOpMoves()
    {
        using var directory = new TempDirectory();
        var library = new EffectPackageLibrary(directory.Path);
        var a = Definition("Z first"); var b = Definition("A second"); var c = Definition("M third");
        library.Save(a); library.Save(b); library.Save(c);
        var savedA = library.Find(a.Id);
        var revision = library.Revision;
        library.MoveBefore(a.Id, a.Id); library.MoveBefore(a.Id, b.Id);
        library.MoveBefore(Guid.NewGuid(), null); library.MoveBefore(a.Id, Guid.NewGuid());
        library.MoveBefore(c.Id, null);
        Assert.Equal(revision, library.Revision);
        library.MoveBefore(a.Id, null);
        Assert.Equal(new[] { b.Id, c.Id, a.Id }, library.Packages.Select(p => p.Id));
        Assert.Equal(revision + 1, library.Revision);
        Assert.Same(savedA, library.Packages[2]);
        Assert.Equal(library.Packages.Select(p => p.Id), new EffectPackageLibrary(directory.Path).Packages.Select(p => p.Id));
        library.Undo(); Assert.Equal(new[] { a.Id, b.Id, c.Id }, library.Packages.Select(p => p.Id));
        library.Redo(); Assert.Equal(new[] { b.Id, c.Id, a.Id }, library.Packages.Select(p => p.Id));
        library.MoveBefore(a.Id, b.Id);
        Assert.Equal(new[] { a.Id, b.Id, c.Id }, library.Packages.Select(p => p.Id));
    }

    [Theory]
    [InlineData("move")]
    [InlineData("undo")]
    [InlineData("redo")]
    public void FailedOrderWriteLeavesMemoryDiskRevisionAndHistoryIntact(string operation)
    {
        using var directory = new TempDirectory();
        var library = new EffectPackageLibrary(directory.Path);
        var a = Definition("A"); var b = Definition("B"); var c = Definition("C");
        library.Save(a); library.Save(b); library.Save(c); library.Undo();
        var revision = library.Revision;
        var path = Path.Combine(directory.Path, "effect-packages.json");
        var saved = File.ReadAllBytes(path);
        var changes = 0;
        library.Changed += () => changes++;
        Action edit = operation switch
        {
            "move" => () => library.MoveBefore(a.Id, null),
            "undo" => library.Undo,
            "redo" => library.Redo,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        using (new BlockedFileReplacement(path))
        {
            var error = Record.Exception(edit);
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString() ?? "Expected file replacement to fail.");
            Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
        }

        Assert.Equal(revision, library.Revision);
        Assert.Equal(0, changes);
        Assert.Equal(new[] { a.Id, b.Id }, library.Packages.Select(p => p.Id));
        Assert.Equal(saved, File.ReadAllBytes(path));
        Assert.Equal(new[] { a.Id, b.Id }, new EffectPackageLibrary(directory.Path).Packages.Select(p => p.Id));
        library.Undo(); Assert.Single(library.Packages);
        library.Redo(); Assert.Equal(new[] { a.Id, b.Id }, library.Packages.Select(p => p.Id));
        library.Redo(); Assert.Equal(new[] { a.Id, b.Id, c.Id }, library.Packages.Select(p => p.Id));
        Assert.Empty(Directory.GetFiles(directory.Path, "*.tmp"));
    }

    [AvaloniaTheory]
    [InlineData(false, 700)]
    [InlineData(true, 900)]
    [InlineData(false, 1200)]
    public void ManagerGroupsPaneActionsSearchSeparatorsAndNote(bool dark, int width)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        vm.IsDarkMode = dark;
        var owner = new MainWindow(vm) { WindowState = WindowState.Normal }; owner.Show();
        vm.Packages.Save(Definition("Z first")); vm.Packages.Save(Definition("A second"));
        var manager = new EffectPackageManagerWindow(vm) { Width = width }; manager.Show(owner); Layout();
        var search = Named<TextBox>(manager, "PackageSearch");
        var list = Named<ListBox>(manager, "PackageList");
        var box = Named<Border>(manager, "PackagePanesBox");
        var note = Named<TextBlock>(manager, "PackageNote");
        Assert.Equal(1, box.BorderThickness.Left);
        Assert.StartsWith("Note: ", note.Text);
        Assert.True(At(Button(manager, "New…"), manager).Y < At(search, manager).Y);
        Assert.True(At(Button(manager, "Undo library change"), manager).X > At(Button(manager, "Import…"), manager).X);
        Assert.True(search.Bounds.Width <= list.Bounds.Width);
        foreach (var label in new[] { "Edit…", "Export…", "Duplicate", "Delete" })
        {
            var button = Button(manager, label);
            Assert.True(At(button, manager, 0).X >= At(list, manager, list.Bounds.Width).X);
            Assert.True(At(button, manager).Y < At(Named<TextBlock>(manager, "PackageDetailDescription"), manager).Y);
            var header = Assert.IsType<Border>(button.Parent!.Parent);
            Assert.InRange(Math.Abs(At(button, manager).Y - At(header, manager).Y), 0, 1);
        }
        var close = Button(manager, "Close");
        Assert.InRange(Math.Abs(At(close, manager).Y - At(note, manager).Y), 0, 1);
        Assert.True(At(note, manager, note.Bounds.Width).X < At(close, manager, 0).X);
        Assert.False(Named<TextBlock>(manager, "PackageStatus").IsVisible);
        Assert.InRange(At(close, manager, 0, 0).Y - At(box, manager, 0, box.Bounds.Height).Y, 11, 13);
        Assert.DoesNotContain(manager.GetVisualDescendants().OfType<TextBlock>(), t => t.Name == "PackageDetailName");
        var sections = new[] { "PackageDetailDescription", "PackageDetailEffects" }
            .Select(n => Named<TextBlock>(manager, n)).ToArray();
        Assert.Equal(1, ((Border)sections[0].Parent!.Parent!).BorderThickness.Bottom);
        foreach (var (section, heading) in sections.Zip(new[] { "Description:", "Effects:" }))
        {
            var content = Assert.IsType<StackPanel>(section.Parent);
            var label = Assert.IsType<TextBlock>(content.Children[0]);
            Assert.Equal(heading, label.Text);
            Assert.Equal(Avalonia.Media.FontWeight.Bold, label.FontWeight);
            Assert.True(At(label, manager).Y < At(section, manager).Y);
        }
        Assert.Equal("Description of Z first", sections[0].Text);
        Assert.Equal("1. Gain", sections[1].Text);
        Assert.All(manager.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("packageListRow")),
            b => Assert.Equal(1, b.BorderThickness.Bottom));
        Assert.Equal(new[] { "Z first", "A second" }, list.Items.Cast<EffectPackageDefinition>().Select(p => p.Name));
        search.Text = "nothing matches"; Layout();
        Assert.Empty(list.Items);
        Assert.False(Button(manager, "Edit…").IsEnabled);
        Assert.Equal("No package selected.", sections[0].Text);
        Assert.Equal("", sections[1].Text);
        search.Text = ""; Layout();
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts"); Directory.CreateDirectory(artifacts);
        using (var frame = manager.CaptureRenderedFrame()) frame!.Save(Path.Combine(artifacts, $"package-manager-{dark}-{width}.png"), PngOptions.Default);
        manager.Close(); owner.Close(); Layout();
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PointerReorderingPreservesSelectionProjectAndFilteredHiddenEntries(bool filtered, bool upward)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        var a = Definition("Match Z"); var hidden = Definition("Hidden"); var b = Definition("Match A"); var c = Definition("Match M");
        foreach (var p in new[] { a, hidden, b, c }) vm.Packages.Save(p);
        var before = vm.Project;
        var manager = new EffectPackageManagerWindow(vm); manager.Show(); Layout();
        if (filtered) { Named<TextBox>(manager, "PackageSearch").Text = "Match"; Layout(); }
        var source = upward ? c : a;
        var target = Item(manager, upward ? a.Id : c.Id);
        var drop = At(target, manager, y: upward ? 2 : target.Bounds.Height - 2);
        var revision = vm.Packages.Revision;
        Drag(manager, Item(manager, source.Id), drop, false);
        Assert.Equal(revision, vm.Packages.Revision);
        Assert.True(Named<Border>(manager, "PackageDropIndicator").IsVisible);
        Assert.Contains("dragging", Item(manager, source.Id).Classes);
        manager.MouseUp(drop, MouseButton.Left); Layout();
        var expected = upward ? new[] { c.Id, a.Id, hidden.Id, b.Id } : new[] { hidden.Id, b.Id, c.Id, a.Id };
        Assert.Equal(expected, vm.Packages.Packages.Select(p => p.Id));
        Assert.Equal(revision + 1, vm.Packages.Revision);
        Assert.Equal(source.Id, ((EffectPackageDefinition)Named<ListBox>(manager, "PackageList").SelectedItem!).Id);
        Assert.Same(before, vm.Project); Assert.False(vm.IsDirty);
        vm.Packages.Undo(); Layout();
        Assert.Equal(new[] { a.Id, hidden.Id, b.Id, c.Id }, vm.Packages.Packages.Select(p => p.Id));
        vm.Packages.Redo(); Layout();
        Assert.Equal(expected, vm.Packages.Packages.Select(p => p.Id));
        manager.Close(); Layout();
    }

    [AvaloniaTheory]
    [InlineData("escape")]
    [InlineData("outside")]
    [InlineData("capture")]
    [InlineData("filter")]
    [InlineData("library")]
    [InlineData("close")]
    public void CancelledDragsNeverChangeLibraryOrder(string reason)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        var a = Definition("A"); var b = Definition("B");
        vm.Packages.Save(a); vm.Packages.Save(b);
        var manager = new EffectPackageManagerWindow(vm); manager.Show(); Layout();
        var target = Item(manager, b.Id);
        var drop = At(target, manager, y: target.Bounds.Height - 2);
        IPointer? pointer = null;
        manager.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        Drag(manager, Item(manager, a.Id), drop, false);
        var revision = vm.Packages.Revision;
        var indicator = Named<Border>(manager, "PackageDropIndicator");
        if (reason == "escape") manager.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        else if (reason == "filter") Named<TextBox>(manager, "PackageSearch").Text = "B";
        else if (reason == "library") { vm.Packages.Save(b with { Description = "Changed" }); revision++; }
        else if (reason == "capture") pointer!.Capture(Named<ListBox>(manager, "PackageList"));
        else if (reason == "close") manager.Close();
        else drop = new Point(0, 0);
        if (reason != "close") manager.MouseUp(drop, MouseButton.Left);
        Layout();
        Assert.Equal(revision, vm.Packages.Revision);
        Assert.Equal(new[] { a.Id, b.Id }, vm.Packages.Packages.Select(p => p.Id));
        Assert.False(indicator.IsVisible);
        manager.Close(); Layout();
    }

    [AvaloniaFact]
    public void SidePanelsHaveGenerousBoundsAndRestoreAfterWindowConstraintsWithoutEditing()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        var before = vm.Project;
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Width = 2200 }; window.Show(); Layout();
        var inspector = Named<Border>(window, "Inspector");
        var splitter = Named<GridSplitter>(window, "InspectorSplitter");
        var press = At(splitter, window, 2);
        Drag(window, splitter, press + new Vector(-1500, 0));
        Assert.InRange(inspector.Bounds.Width, 1198, 1202);
        window.Width = 1200; Layout();
        Assert.InRange(inspector.Bounds.Width, 200, 755);
        window.Width = 2200; Layout();
        Assert.InRange(inspector.Bounds.Width, 1198, 1202);
        // Give the track controls enough room to reach their own generous limit.
        press = At(splitter, window, 2);
        Drag(window, splitter, press + new Vector(1500, 0));
        Assert.InRange(inspector.Bounds.Width, 199, 201);
        var grip = Named<Thumb>(window, "TrackHeadersWidthGrip");
        press = At(grip, window, 2);
        window.MouseDown(press, MouseButton.Left); window.MouseMove(press + new Vector(1400, 0));
        window.MouseUp(press + new Vector(1400, 0), MouseButton.Left); Layout();
        AssertTrackWidth(window, 1000);
        window.Width = 760; Layout();
        Assert.InRange(Named<Grid>(window, "TimelineTracksRow").ColumnDefinitions[0].ActualWidth, 200, 520);
        window.Width = 2200; Layout(); AssertTrackWidth(window, 1000);
        grip.Focus(); window.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, null); Layout();
        AssertTrackWidth(window, 990);
        press = At(grip, window, 2);
        window.MouseDown(press, MouseButton.Left); window.MouseMove(press + new Vector(-2000, 0));
        window.MouseUp(press + new Vector(-2000, 0), MouseButton.Left); Layout();
        AssertTrackWidth(window, 200);
        Assert.Same(before, vm.Project); Assert.False(vm.IsDirty);
        window.Close(); Layout();
    }
    private static void AssertTrackWidth(Window window, double width)
    {
        foreach (var name in new[] { "TimelineRulerRow", "TimelineTracksRow", "TimelineScrollbarRow" })
            Assert.InRange(Named<Grid>(window, name).ColumnDefinitions[0].ActualWidth, width - 1, width + 1);
        var grip = Named<Thumb>(window, "TrackHeadersWidthGrip");
        Assert.Equal(width - 5, grip.Margin.Left);
    }

    [AvaloniaFact]
    public async Task LongListAutoScrollsAndEscapeCancelsWithoutPublishing()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        for (var i = 0; i < 40; i++) vm.Packages.Save(Definition("Package " + i));
        var revision = vm.Packages.Revision;
        var manager = new EffectPackageManagerWindow(vm) { Height = 400 }; manager.Show(); Layout();
        var list = Named<ListBox>(manager, "PackageList");
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().Single();
        var host = Named<Grid>(manager, "PackageListHost");
        var drop = At(host, manager, y: host.Bounds.Height - 8);
        Drag(manager, Item(manager, vm.Packages.Packages[0].Id), drop, false);
        await Task.Delay(200); Layout();
        Assert.True(scroll.Offset.Y > 0);
        Assert.True(Named<Border>(manager, "PackageDropIndicator").IsVisible);
        manager.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        manager.MouseUp(drop, MouseButton.Left); Layout();
        Assert.Equal(revision, vm.Packages.Revision);
        manager.Close(); Layout();
    }

    [AvaloniaFact]
    public void OrderUpdatesTheAddMenuAndFailedPointerCommitShowsErrorWithoutChangingSelection()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        var a = Definition("Z"); var b = Definition("A");
        vm.Packages.Save(a); vm.Packages.Save(b);
        var owner = new MainWindow(vm) { WindowState = WindowState.Normal }; owner.Show(); Layout();
        var manager = new EffectPackageManagerWindow(vm); manager.Show(owner); Layout();
        var target = Item(manager, b.Id);
        var drop = At(target, manager, y: target.Bounds.Height - 2);
        var libraryPath = Path.Combine(directory.Path, "EffectPackages", "effect-packages.json");
        var revision = vm.Packages.Revision;
        using (new BlockedFileReplacement(libraryPath))
            Drag(manager, Item(manager, a.Id), drop);
        Assert.Equal(revision, vm.Packages.Revision);
        Assert.False(string.IsNullOrEmpty(Named<TextBlock>(manager, "PackageStatus").Text));
        Assert.True(Named<TextBlock>(manager, "PackageStatus").IsVisible);
        Assert.Equal(a.Id, ((EffectPackageDefinition)Named<ListBox>(manager, "PackageList").SelectedItem!).Id);
        Drag(manager, Item(manager, a.Id), drop);
        Assert.False(Named<TextBlock>(manager, "PackageStatus").IsVisible);
        // Menu children can be outside the visual tree until opened.
        var effects = Named<Menu>(owner, "EditorMenuBar").Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Effects"));
        var menu = effects.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Add Effect Package"));
        Assert.Equal(new[] { "A", "Z" }, menu.Items.OfType<MenuItem>().Select(m => m.Header));
        manager.Close(); owner.Close(); Layout();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void LabeledDetailsScrollAtMinimumSizeWhileFooterStaysCompact(bool dark)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        vm.IsDarkMode = dark;
        var owner = new MainWindow(vm) { WindowState = WindowState.Normal }; owner.Show();
        var definition = Definition("A name shown only in the list") with
        {
            Description = string.Concat(Enumerable.Repeat("A long description that wraps within the details pane. ", 20)).Trim(),
            Effects = Enumerable.Repeat(new EffectSpec(EffectKind.Gain, 2), 30).ToImmutableArray()
        };
        vm.Packages.Save(definition);
        var project = vm.Project;
        var revision = vm.Packages.Revision;
        var manager = new EffectPackageManagerWindow(vm) { Width = 700, Height = 380 }; manager.Show(owner); Layout();
        var description = Named<TextBlock>(manager, "PackageDetailDescription");
        var effects = Named<TextBlock>(manager, "PackageDetailEffects");
        Assert.Equal(definition.Description, description.Text);
        Assert.EndsWith("30. Gain", effects.Text);
        var scroll = description.GetVisualAncestors().OfType<ScrollViewer>().Single();
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
        Assert.Equal(0, scroll.Offset.X);
        scroll.Offset = new Vector(0, scroll.Extent.Height); Layout();
        var note = Named<TextBlock>(manager, "PackageNote");
        var close = Button(manager, "Close");
        Assert.True(note.IsEffectivelyVisible);
        Assert.InRange(Math.Abs(At(close, manager).Y - At(note, manager).Y), 0, 1);
        Assert.True(At(note, manager, note.Bounds.Width).X < At(close, manager, 0).X);
        Assert.Single(manager.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == definition.Name);
        Assert.Same(project, vm.Project);
        Assert.Equal(revision, vm.Packages.Revision);
        manager.MouseDown(At(close, manager, close.Bounds.Width / 2), MouseButton.Left);
        manager.MouseUp(At(close, manager, close.Bounds.Width / 2), MouseButton.Left); Layout();
        Assert.False(manager.IsVisible);
        owner.Close(); Layout();
    }
}
