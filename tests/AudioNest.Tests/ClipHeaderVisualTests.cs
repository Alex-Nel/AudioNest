using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Persistence;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using SkiaSharp;
using Xunit;

namespace AudioNest.Tests;

public sealed class ClipHeaderVisualTests
{
    private static void Layout() { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }

    [AvaloniaFact]
    public async Task OverviewWaveformKeepsTheSamePeakColumnsWhenScrollingOnePixel()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend
        {
            DecodeAudio = (_, format) =>
            {
                var samples = new float[480000 * format.Channels];
                samples[53600 * format.Channels] = 1; // 100.5 pixels at 90 pixels/second.
                return new DecodedAudio(format, samples);
            }
        };
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend),
            backend, new JsonProjectStore(), directory.Path);
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Width = 1150, Height = 700 };
        window.Show();
        Layout();
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        var scroll = window.FindControl<ScrollViewer>("TimelineScroll")!;

        SKColor[] PeakRow(int offset)
        {
            scroll.Offset = new Vector(offset, 0);
            Layout();
            Assert.Equal(offset, scroll.Offset.X);
            using var frame = window.CaptureRenderedFrame();
            using var stream = new MemoryStream();
            frame!.Save(stream, PngOptions.Default);
            stream.Position = 0;
            using var pixels = SKBitmap.Decode(stream);
            var start = canvas.TranslatePoint(new Point(92 - offset, 70), window)!.Value;
            return Enumerable.Range(0, 16).Select(i => pixels.GetPixel(
                (int)Math.Round((start.X + i) * window.RenderScaling),
                (int)Math.Round(start.Y * window.RenderScaling))).ToArray();
        }

        try
        {
            var before = PeakRow(0);
            Assert.True(before.Distinct().Count() > 1);
            Assert.Equal(before, PeakRow(1));
        }
        finally { vm.New(); window.Close(); Layout(); }
    }

    [AvaloniaTheory]
    [InlineData(false, false, 164)]
    [InlineData(false, true, 300)]
    [InlineData(true, false, 300)]
    [InlineData(true, true, 164)]
    public async Task ClipTitleStripIsDarkerSeparatedAndCloserToTopWithoutChangingHitTesting(bool dark, bool selected, int height)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480000 };
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend),
            backend, new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        var track = vm.Project.Tracks[0];
        var clip = track.Clips.Single();
        vm.IsDarkMode = dark;
        vm.SetTrackHeight(track.Id, height);
        if (selected) vm.Select(track.Id, clip.Id);
        else vm.ClearSelection();
        var project = vm.Project;
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 700 }; window.Show(); Layout();
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        using var frame = window.CaptureRenderedFrame();
        using var stream = new MemoryStream();
        frame!.Save(stream, PngOptions.Default); stream.Position = 0;
        using var pixels = SKBitmap.Decode(stream);
        SKColor Pixel(double x, double y)
        {
            var point = canvas.TranslatePoint(new Point(x, y), window)!.Value;
            return pixels.GetPixel((int)Math.Round(point.X * window.RenderScaling), (int)Math.Round(point.Y * window.RenderScaling));
        }
        // Sample clear regions away from the label, wave, playhead and clip border.
        var header = Pixel(280, 18);
        var body = Pixel(280, 45);
        Assert.True(header.Red < body.Red && header.Green < body.Green && header.Blue < body.Blue);
        Assert.Equal(SKColor.Parse(dark ? "#45474B" : "#CED0D3"), Pixel(280, 29));
        Assert.Equal(selected ? SKColor.Parse(dark ? "#30465B" : "#BDD4E8") :
            SKColor.Parse(dark ? "#303840" : "#D4DDE5"), header);
        // Check the text occupies the upper portion of the 24-pixel strip.
        var upperLabelPixels = Enumerable.Range(14, 5).SelectMany(y => Enumerable.Range(9, 180).Select(x => Pixel(x, y)));
        Assert.Contains(upperLabelPixels, pixel =>
        {
            return dark ? pixel.Red > 170 && pixel.Green > 170 && pixel.Blue > 170 :
                pixel.Red < 100 && pixel.Green < 100 && pixel.Blue < 100;
        });
        Assert.Same(project, vm.Project);
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts"); Directory.CreateDirectory(artifacts);
        frame.Save(Path.Combine(artifacts, $"clip-header-{dark}-{selected}-{height}.png"), PngOptions.Default);
        // Clicking the title strip still selects; dragging it still moves a clip.
        var press = canvas.TranslatePoint(new Point(80, 18), window)!.Value;
        window.MouseDown(press, MouseButton.Left); window.MouseUp(press, MouseButton.Left); Layout();
        Assert.Equal(clip.Id, vm.SelectedClipId);
        Assert.Same(project, vm.Project);
        var cursor = vm.Position;
        window.MouseDown(press, MouseButton.Left);
        window.MouseMove(press + new Vector(40, 0));
        window.MouseUp(press + new Vector(40, 0), MouseButton.Left); Layout();
        Assert.True(vm.SelectedClip!.Start > 0);
        Assert.Equal(cursor, vm.Position);
        vm.Undo(); Assert.Same(project, vm.Project);
        vm.New(); window.Close(); Layout();
    }

    [AvaloniaTheory]
    [InlineData(false, false, 164, false)]
    [InlineData(false, true, 300, false)]
    [InlineData(true, false, 300, false)]
    [InlineData(true, true, 164, false)]
    [InlineData(false, true, 164, true)]
    [InlineData(true, true, 300, true)]
    public async Task OverFullScaleWaveformsStayBelowTitleAndInsideBottomBorder(bool dark, bool selected, int height, bool recording)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend
        {
            DecodeAudio = (_, format) => new DecodedAudio(format,
                Enumerable.Range(0, 480000 * format.Channels).Select(i => i % 2 == 0 ? float.MaxValue : -float.MaxValue).ToArray())
        };
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend),
            backend, new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
        vm.IsDarkMode = dark;
        vm.SetTrackHeight(vm.Project.Tracks[0].Id, height);
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 700 }; window.Show(); Layout();
        if (recording)
        {
            vm.Record();
            backend.Recording!.Preview.Append(Enumerable.Range(0, 480000 * 2).Select(i => i % 2 == 0 ? 8f : -8f).ToArray());
            vm.Tick();
        }
        else
        {
            await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
            if (selected) vm.Select(vm.Project.Tracks[0].Id, vm.Project.Tracks[0].Clips.Single().Id);
            else vm.ClearSelection();
        }
        Layout();
        var project = vm.Project;
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        using var frame = window.CaptureRenderedFrame();
        using var stream = new MemoryStream();
        frame!.Save(stream, PngOptions.Default); stream.Position = 0;
        using var pixels = SKBitmap.Decode(stream);
        SKColor Pixel(int x, int y)
        {
            var point = canvas.TranslatePoint(new Point(x, y), window)!.Value;
            return pixels.GetPixel((int)Math.Round(point.X * window.RenderScaling), (int)Math.Round(point.Y * window.RenderScaling));
        }
        var header = SKColor.Parse(selected ? dark ? "#30465B" : "#BDD4E8" : dark ? "#303840" : "#D4DDE5");
        // Entire clear label-strip region remains untouched, not just the text.
        for (var y = 8; y < 29; y++)
            for (var x = 280; x < 320; x++) Assert.Equal(header, Pixel(x, y));
        Assert.Equal(SKColor.Parse(dark ? "#45474B" : "#CED0D3"), Pixel(280, 29));
        // Even enormous peaks still produce a waveform in the body.
        var background = SKColor.Parse(selected ? dark ? "#3C566F" : "#D1E3F3" : dark ? "#3C454E" : "#E2E8ED");
        Assert.NotEqual(background, Pixel(280, 45));
        // At the bottom, waveform columns (even x) must match the untouched
        // gaps (odd x), including selection-border antialiasing.
        Assert.Equal(Pixel(281, height - 10), Pixel(280, height - 10));
        var outline = recording ? new SKColor(205, 92, 92) : SKColor.Parse(selected ?
            dark ? "#8CBDFA" : "#2864A0" : dark ? "#45474B" : "#CED0D3");
        Assert.Equal(outline, Pixel(280, height - 9));
        Assert.Same(project, vm.Project);
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts"); Directory.CreateDirectory(artifacts);
        frame.Save(Path.Combine(artifacts, $"waveform-contained-{dark}-{selected}-{height}-{recording}.png"), PngOptions.Default);
        if (recording) await vm.StopAsync();
        vm.New(); window.Close(); Layout();
    }

    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StackedClipsHaveMatchingVisibleTopAndBottomGaps(bool dark, bool selected)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 480000 };
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend),
            backend, new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
        await vm.ImportAsync(TestProjects.WriteWave(directory.Path));
        vm.Edit("Stack clips", project => project with
        {
            Tracks =
            [
                project.Tracks[0],
                project.Tracks[0] with { Id = Guid.NewGuid(), Clips = [project.Tracks[0].Clips[0] with { Id = Guid.NewGuid() }] },
                project.Tracks[0] with { Id = Guid.NewGuid(), Clips = [project.Tracks[0].Clips[0] with { Id = Guid.NewGuid() }] }
            ]
        });
        vm.IsDarkMode = dark;
        var heights = new[] { 164, 200, 260 };
        for (var i = 0; i < heights.Length; i++) vm.SetTrackHeight(vm.Project.Tracks[i].Id, heights[i]);
        if (selected)
            foreach (var track in vm.Project.Tracks) vm.Select(track.Id, track.Clips.Single().Id, additive: true);
        else vm.ClearSelection();
        var before = vm.Project;
        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Height = 1000 }; window.Show(); Layout();
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        using var frame = window.CaptureRenderedFrame();
        using var stream = new MemoryStream();
        frame!.Save(stream, PngOptions.Default); stream.Position = 0;
        using var pixels = SKBitmap.Decode(stream);
        SKColor Pixel(int y)
        {
            var point = canvas.TranslatePoint(new Point(280, y), window)!.Value;
            return pixels.GetPixel((int)Math.Round(point.X * window.RenderScaling), (int)Math.Round(point.Y * window.RenderScaling));
        }
        var top = 0;
        for (var i = 0; i < heights.Length; i++)
        {
            var surface = SKColor.Parse(dark ? i % 2 == 0 ? "#202124" : "#252629" : i % 2 == 0 ? "#E6E7E9" : "#E1E2E4");
            var topGap = Enumerable.Range(0, 20).TakeWhile(offset => Pixel(top + offset) == surface).Count();
            // Skip the two antialiased separator rows when measuring clear space.
            var bottomGap = Enumerable.Range(0, 20).TakeWhile(offset => Pixel(top + heights[i] - 3 - offset) == surface).Count();
            Assert.Equal(6, topGap);
            Assert.Equal(topGap, bottomGap);
            top += heights[i];
        }
        Assert.Same(before, vm.Project);
        var artifacts = Path.Combine(AppContext.BaseDirectory, "ui-artifacts"); Directory.CreateDirectory(artifacts);
        frame.Save(Path.Combine(artifacts, $"clip-gaps-{dark}-{selected}.png"), PngOptions.Default);
        // The newly exposed top edge and bottom gap agree with hit testing.
        var first = vm.Project.Tracks[0];
        var pointAtTop = canvas.TranslatePoint(new Point(80, 6.5), window)!.Value;
        window.MouseDown(pointAtTop, MouseButton.Left); window.MouseUp(pointAtTop, MouseButton.Left); Layout();
        Assert.Equal(first.Clips[0].Id, vm.SelectedClipId);
        var pointInGap = canvas.TranslatePoint(new Point(80, heights[0] - 7), window)!.Value;
        window.MouseDown(pointInGap, MouseButton.Left); window.MouseUp(pointInGap, MouseButton.Left); Layout();
        Assert.Null(vm.SelectedClipId);
        Assert.Same(before, vm.Project);
        vm.New(); window.Close(); Layout();
    }
}
