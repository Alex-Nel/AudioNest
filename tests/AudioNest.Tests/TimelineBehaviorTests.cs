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
using Xunit;

namespace AudioNest.Tests;

public sealed class TimelineBehaviorTests
{
    private static MainViewModel Create(FakeBackend backend, TempDirectory directory) =>
        new(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend), backend,
            new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    private static Point At(Control control, Window window, Point point) => control.TranslatePoint(point, window)!.Value;
    private static void Click(Window window, Control control, Point point, MouseButton button = MouseButton.Left)
    {
        var pos = At(control, window, point);
        window.MouseDown(pos, button);
        window.MouseUp(pos, button);
        Layout();
    }
    private static void Close(Window window, MainViewModel vm) { vm.New(); window.Close(); Layout(); }

    [AvaloniaFact]
    public void IndexedTimelinePreservesPaintOrderAndEdgeHitsAfterScrolling()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        var session = new ProjectSession();
        var library = new AudioLibrary(backend);
        using var vm = new MainViewModel(session, library, new AudioTransport(backend), backend,
            new JsonProjectStore(), directory.Path);
        library.Add(TestProjects.AssetId, TestProjects.Buffer(48000));
        var project = TestProjects.Create(48000);
        var template = project.Tracks[0].Clips[0];
        var clips = Enumerable.Range(0, 2000).Reverse().Select(i => template with
        {
            Id = Guid.NewGuid(), Start = i * 48000L
        }).ToArray();
        var top = template with { Id = Guid.NewGuid(), Start = 1500L * 48000, Length = 24000 };
        session.Open(project with { Tracks = [project.Tracks[0] with { Clips = [.. clips, top] }] });
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        var scroll = window.FindControl<ScrollViewer>("TimelineScroll")!;
        scroll.Offset = new Vector(1500 * vm.PixelsPerSecond, 0);
        Layout();
        Click(window, canvas, new Point(22, 60));
        Assert.Equal(top.Id, vm.SelectedClip!.Id);
        Click(window, canvas, new Point(46, 60));
        Assert.Equal(clips[499].Id, vm.SelectedClip!.Id);
        Click(window, canvas, new Point(91, 60));
        Assert.Equal(clips[498].Id, vm.SelectedClip!.Id);
        Close(window, vm);
    }

    [AvaloniaFact]
    public void MaximumZoomKeepsRulerWaveformAndEditsAlignedBeyondTwoBillionPixels()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        var session = new ProjectSession();
        var library = new AudioLibrary(backend);
        using var vm = new MainViewModel(session, library, new AudioTransport(backend), backend,
            new JsonProjectStore(), directory.Path);
        const long start = 13L * 3600 * 48000 + 17;
        library.Add(TestProjects.AssetId, TestProjects.Buffer(48000));
        session.Open(TestProjects.Create(48000, start));
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var scroll = window.FindControl<ScrollViewer>("TimelineScroll")!;
        var ruler = window.FindControl<TimelineRulerControl>("TimelineRuler")!;
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        Assert.Equal(90, vm.PixelsPerSecond);
        vm.Seek(start + 200);
        window.ZoomAroundPlayhead(1000); Layout();
        Assert.Equal(48000, vm.PixelsPerSecond);
        Assert.True(scroll.Extent.Width > int.MaxValue);
        Assert.Equal(scroll.Viewport.Width / 2, vm.Position - scroll.Offset.X, 1);
        scroll.Offset = new Vector(start - 100, 0);
        Layout();
        Assert.Equal(start - 100, scroll.Offset.X);
        Assert.Equal(scroll.Viewport.Width, canvas.Bounds.Width);
        Click(window, ruler, new Point(219, 12));
        Assert.Equal(start + 119, vm.Position);
        Click(window, ruler, new Point(220, 12));
        Assert.Equal(start + 120, vm.Position);
        vm.SetTool(TimelineTool.Razor);
        window.MouseMove(At(canvas, window, new Point(221, 60))); Layout();
        var guide = Assert.IsType<Border>(canvas.Child);
        Assert.True(guide.IsVisible);
        Assert.Equal(221, guide.TranslatePoint(new Rect(guide.Bounds.Size).Center, canvas)!.Value.X, 2);
        Click(window, canvas, new Point(221, 60));
        Assert.Equal(start + 121, vm.Project.Tracks[0].Clips[1].Start);
        vm.Undo();
        vm.SetTool(TimelineTool.Selection);
        var edge = At(canvas, window, new Point(100, 60));
        window.MouseDown(edge, MouseButton.Left);
        window.MouseMove(edge + new Vector(1, 0));
        window.MouseUp(edge + new Vector(1, 0), MouseButton.Left);
        Assert.Equal(start + 1, vm.Project.Tracks[0].Clips[0].Start);
        Assert.Equal(1, vm.Project.Tracks[0].Clips[0].SourceOffset);
        vm.Undo();
        Click(window, window.FindControl<Button>("FitButton")!, new Point(20, 20));
        Assert.Equal(.1, vm.PixelsPerSecond);
        Assert.Equal(0, scroll.Offset.X);
        Close(window, vm);
    }

    [AvaloniaFact]
    public async Task ForwardToolSelectsByTimeInOneTrackAndDragsEvenFromAnEdge()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 };
        using var vm = Create(backend, directory);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        var track = vm.Project.Tracks[0];
        var first = track.Clips[0];
        var anchor = first with { Id = Guid.NewGuid(), Start = 48000 };
        var later = first with { Id = Guid.NewGuid(), Start = 144000 };
        var other = new AudioTrack { Clips = [later with { Id = Guid.NewGuid() }] };
        vm.Edit("Arrange", p => p with { Tracks = [track with { Clips = [later, first, anchor] }, other] });
        vm.Select(other.Id, other.Clips[0].Id);
        var before = vm.Project;
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        var button = window.FindControl<Avalonia.Controls.Primitives.ToggleButton>("TrackSelectForwardToolButton")!;
        Click(window, button, new Point(20, 20));
        Assert.True(vm.IsTrackSelectForwardTool);
        var forwardCursor = canvas.Cursor;
        Assert.NotNull(forwardCursor);
        Assert.NotSame(Cursor.Default, forwardCursor);
        Click(window, canvas, new Point(120, 60));
        Assert.True(vm.SelectedClipIds.SetEquals([anchor.Id, later.Id]));
        Assert.Equal(anchor.Id, vm.SelectedClipId);
        Assert.Same(before, vm.Project);
        var start = At(canvas, window, new Point(91, 60));
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(start + new Vector(45, 0));
        window.MouseUp(start + new Vector(45, 0), MouseButton.Left);
        Layout();
        Assert.Equal(72000, vm.SelectedClip!.Start);
        Assert.Equal(48000, vm.SelectedClip.Length);
        Assert.Equal(168000, vm.Project.Tracks[0].Clips.Single(c => c.Id == later.Id).Start);
        Assert.Equal(other, vm.Project.Tracks[1]);
        vm.Undo();
        Assert.Same(before, vm.Project);
        Click(window, canvas, new Point(300, 60));
        Assert.Equal(later.Id, Assert.Single(vm.SelectedClipIds));
        Assert.Same(forwardCursor, canvas.Cursor);
        vm.SetTool(TimelineTool.Razor);
        Assert.NotSame(forwardCursor, canvas.Cursor);
        vm.SetTool(TimelineTool.Selection);
        Assert.Same(Cursor.Default, canvas.Cursor);
        Close(window, vm);
    }

    [AvaloniaFact]
    public async Task HandPansBothAxesAndZoomsAroundThePressWithoutEditing()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 * 20 };
        using var vm = Create(backend, directory);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        for (var i = 0; i < 9; i++) vm.AddTrack();
        var project = vm.Project;
        var track = project.Tracks[0];
        vm.Select(track.Id, track.Clips[0].Id);
        vm.Seek(100);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        var scroll = window.FindControl<ScrollViewer>("TimelineScroll")!;
        var vertical = window.FindControl<ScrollViewer>("TracksVerticalScroll")!;
        var ruler = window.FindControl<ScrollViewer>("RulerScroll")!;
        window.KeyPressQwerty(PhysicalKey.H, RawInputModifiers.None);
        Assert.True(vm.IsHandTool);
        var start = At(canvas, window, new Point(220, 80));
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(start - new Vector(80, 40));
        window.MouseUp(start - new Vector(80, 40), MouseButton.Left);
        Layout();
        Assert.Equal(80, scroll.Offset.X, 1);
        Assert.Equal(40, vertical.Offset.Y, 1);
        Assert.Equal(scroll.Offset.X, ruler.Offset.X);
        var scale = vm.PixelsPerSecond;
        window.MouseDown(start, MouseButton.Right);
        window.MouseMove(start + new Vector(120, 0)); Layout();
        Assert.Equal(scale * 2, vm.PixelsPerSecond, 2);
        Assert.Equal(380, scroll.Offset.X, 1);
        window.MouseMove(start); Layout();
        window.MouseUp(start, MouseButton.Right); Layout();
        Assert.Equal(scale, vm.PixelsPerSecond, 2);
        Assert.Equal(80, scroll.Offset.X, 1);
        Assert.Equal(40, vertical.Offset.Y, 1);
        Assert.False(canvas.ContextMenu?.IsOpen == true);
        Assert.Same(project, vm.Project);
        Assert.Equal(track.Clips[0].Id, vm.SelectedClipId);
        Assert.Equal(100, vm.Position);
        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.None);
        Assert.True(vm.IsTrackSelectForwardTool);
        Close(window, vm);
    }

    [AvaloniaFact]
    public async Task EdgeDragTrimsAndReexpandsWithOneUndoAndRazorSplitsAtMouseNotCursor()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 96000 };
        using var vm = Create(backend, directory);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        vm.Seek(48000);
        void Drag(double from, double to)
        {
            window.MouseDown(At(canvas, window, new Point(from, 70)), MouseButton.Left);
            window.MouseMove(At(canvas, window, new Point(to, 70)));
            window.MouseUp(At(canvas, window, new Point(to, 70)), MouseButton.Left);
            Layout();
        }
        Drag(0, 45);
        var clip = vm.Project.Tracks[0].Clips[0];
        Assert.Equal(24000, clip.Start);
        Assert.Equal(24000, clip.SourceOffset);
        Assert.Equal(72000, clip.Length);
        Assert.Equal(48000, vm.Position);
        Drag(45, 0);
        Assert.Equal(0, vm.Project.Tracks[0].Clips[0].SourceOffset);
        Drag(180, 135);
        Assert.Equal(72000, vm.Project.Tracks[0].Clips[0].Length);
        Drag(135, 180);
        Assert.Equal(96000, vm.Project.Tracks[0].Clips[0].Length);
        vm.Undo();
        Assert.Equal(72000, vm.Project.Tracks[0].Clips[0].Length);
        vm.Redo();
        window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.None);
        Assert.True(vm.IsRazorTool);
        var guide = Assert.IsType<Border>(canvas.Child);
        window.MouseMove(At(canvas, window, new Point(90, 70)));
        Layout();
        Assert.True(guide.IsVisible);
        Assert.False(guide.IsHitTestVisible);
        var preview = guide.TranslatePoint(new Rect(guide.Bounds.Size).Center, canvas)!.Value;
        Assert.Equal(90, preview.X, 2);
        Assert.InRange(preview.Y, guide.Bounds.Height / 2, vm.TrackHeight(vm.Project.Tracks[0].Id) - guide.Bounds.Height / 2);
        window.MouseMove(At(canvas, window, new Point(200, 70)));
        Assert.False(guide.IsVisible);
        window.MouseMove(At(canvas, window, new Point(90, 70)));
        Click(window, canvas, new Point(90, 70));
        Assert.False(guide.IsVisible);
        Assert.Equal(2, vm.Project.Tracks[0].Clips.Length);
        Assert.Equal(48000, vm.Project.Tracks[0].Clips[1].SourceOffset);
        Assert.Equal(48000, vm.Position);
        vm.Undo();
        Assert.Single(vm.Project.Tracks[0].Clips);
        Assert.True(guide.IsVisible);
        window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.None);
        Assert.True(vm.IsSelectionTool);
        Assert.False(guide.IsVisible);
        Close(window, vm);
    }

    [AvaloniaFact]
    public async Task ClipboardShortcutsPreserveOffsetsEffectsAndSurviveProjectChanges()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 96000 };
        using var vm = Create(backend, directory);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        var track = vm.Project.Tracks[0];
        var id = track.Clips[0].Id;
        vm.Trim(id, 24000, true);
        vm.Select(track.Id, id);
        vm.ApplyGain(-3, false);
        var source = vm.SelectedClip!;
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        canvas.Focus();
        var before = vm.Project;
        window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
        Assert.Same(before, vm.Project);
        Assert.True(vm.CanPaste);
        Assert.True(vm.IsSelectionTool);
        vm.Seek(144000);
        window.KeyPressQwerty(PhysicalKey.X, RawInputModifiers.Control);
        Assert.Empty(vm.Project.Tracks[0].Clips);
        Assert.Equal(144000, vm.Position);
        window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control);
        Assert.Single(vm.Project.Tracks[0].Clips);
        var pasted = vm.SelectedClip!;
        Assert.NotEqual(source.Id, pasted.Id);
        Assert.Equal(144000, pasted.Start);
        Assert.Equal(source.SourceOffset, pasted.SourceOffset);
        Assert.Equal(source.Effects, pasted.Effects);
        vm.Undo();
        Assert.Empty(vm.Project.Tracks[0].Clips);
        vm.Undo();
        Assert.Equal(source, vm.Project.Tracks[0].Clips[0]);
        vm.New();
        vm.Paste();
        Assert.Single(vm.Project.Assets);
        Assert.Single(vm.Project.Tracks[0].Clips);
        Assert.Equal(source.SourceOffset, vm.Project.Tracks[0].Clips[0].SourceOffset);
        var path = Path.Combine(directory.Path, "pasted.audionest");
        await vm.SaveAsync(path);
        await vm.OpenAsync(path);
        Assert.DoesNotContain("Error:", vm.Status);
        Close(window, vm);
    }

    [AvaloniaFact]
    public async Task ContextMenusTargetClickedTimeAndBlankHeaderCanCreateMonoTrack()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 96000 };
        using var vm = Create(backend, directory);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        vm.Seek(24000);
        Click(window, canvas, new Point(270, 70), MouseButton.Right);
        Assert.Equal(new[] { "Mute track" }, canvas.ContextMenu!.Items.OfType<MenuItem>().Select(i => i.Header));
        canvas.ContextMenu.Close();
        Click(window, canvas, new Point(90, 70), MouseButton.Right);
        Assert.NotNull(canvas.ContextMenu);
        var menu = canvas.ContextMenu!;
        var items = menu.Items.OfType<MenuItem>().ToArray();
        Assert.Equal(new[] { "Cut", "Copy", "Paste", "Split here", "Export clip…", "Mute track" }, items.Select(i => i.Header));
        items.Single(i => (string)i.Header! == "Copy").Command!.Execute(null);
        items.Single(i => (string)i.Header! == "Split here").Command!.Execute(null);
        menu.Close();
        Assert.Equal(48000, vm.Project.Tracks[0].Clips[1].Start);
        Assert.Equal(24000, vm.Position);
        Click(window, canvas, new Point(270, 70), MouseButton.Right);
        items = canvas.ContextMenu!.Items.OfType<MenuItem>().ToArray();
        Assert.Equal(new[] { "Paste", "Mute track" }, items.Select(i => i.Header));
        items[0].Command!.Execute(null);
        items.Single(i => (string)i.Header! == "Mute track").Command!.Execute(null);
        Assert.True(vm.Project.Tracks[0].Muted);
        canvas.ContextMenu.Close();
        Assert.Contains(vm.Project.Tracks[0].Clips, c => c.Start == 144000);
        var header = window.FindControl<Border>("TrackHeadersPanel")!;
        Click(window, header, new Point(80, 200), MouseButton.Right);
        Assert.NotNull(header.ContextMenu);
        var mono = header.ContextMenu!.Items.OfType<MenuItem>().Single(i => (string)i.Header! == "Add mono track");
        mono.Command!.Execute(null);
        header.ContextMenu.Close();
        Assert.Equal(TrackChannelLayout.Mono, vm.Project.Tracks[1].Layout);
        Click(window, header, new Point(80, 35), MouseButton.Right);
        Assert.Contains(header.ContextMenu!.Items.OfType<MenuItem>(), item => (string)item.Header! == "Rename track…");
        header.ContextMenu.Close();
        Close(window, vm);
    }

    [AvaloniaFact]
    public async Task ClipboardSnapshotIsIndependentAndPasteIntoNoTracksIsOneUndo()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 96000 };
        using var vm = Create(backend, directory);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        var track = vm.Project.Tracks[0];
        vm.Select(track.Id, track.Clips[0].Id);
        vm.Copy();
        vm.Trim(track.Clips[0].Id, 48000, true);
        vm.DeleteTrack(track.Id);
        vm.Seek(96000);
        vm.Paste();
        Assert.Single(vm.Project.Tracks);
        Assert.Equal(0, vm.SelectedClip!.SourceOffset);
        Assert.Equal(96000, vm.SelectedClip.Length);
        Assert.Equal(96000, vm.SelectedClip.Start);
        vm.Undo();
        Assert.Empty(vm.Project.Tracks);
        vm.Redo();
        Assert.Single(vm.Project.Tracks);
        Assert.Single(vm.Project.Tracks[0].Clips);
    }

    [AvaloniaFact]
    public void ToolbarMenusAreGroupedUniformAndMetersResizeIndependently()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, directory);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show(); Layout();
        var menu = window.FindControl<Menu>("EditorMenuBar")!;
        // Single-command menus have no groups to separate.
        Assert.All(menu.Items.OfType<MenuItem>().Where(section => section.Items.Count > 1 && !Equals(section.Header, "Effects")),
            section => Assert.Contains(section.Items, i => i is Separator));
        var file = menu.Items.OfType<MenuItem>().First();
        Assert.Contains(file.Items.OfType<MenuItem>(), i => (string)i.Header! == "Import audio…");
        var previousRight = At(window.FindControl<Button>("RecordButton")!, window, new Point(42, 0)).X;
        foreach (var name in new[] { "SelectionToolButton", "TrackSelectForwardToolButton", "RazorToolButton",
                     "HandToolButton", "ZoomOutButton", "ZoomInButton", "FitButton", "ImportButton", "SnapButton", "LoopButton" })
        {
            var button = window.FindControl<Button>(name)!;
            Assert.Equal(42, button.Bounds.Width);
            Assert.Equal(42, button.Bounds.Height);
            var left = At(button, window, default).X;
            var startsGroup = name is "SelectionToolButton" or "ZoomOutButton" or "ImportButton" or "SnapButton";
            Assert.Equal(startsGroup ? 21 : 4, left - previousRight);
            previousRight = left + button.Bounds.Width;
        }
        var back = window.FindControl<Button>("SkipBackButton")!;
        var forward = window.FindControl<Button>("SkipForwardButton")!;
        Assert.Equal(back.Bounds.Right + 4, forward.Bounds.Left);
        var meters = window.FindControl<Grid>("LiveMeters")!;
        var splitter = window.FindControl<GridSplitter>("MeterSplitter")!;
        var old = meters.Bounds.Width;
        var point = At(splitter, window, new Point(2, splitter.Bounds.Height / 2));
        window.MouseDown(point, MouseButton.Left);
        window.MouseMove(point + new Vector(-220, 0));
        window.MouseUp(point + new Vector(-220, 0), MouseButton.Left);
        Layout();
        Assert.InRange(meters.Bounds.Width - old, 178, 182);
        window.Close(); Layout();
    }
}
