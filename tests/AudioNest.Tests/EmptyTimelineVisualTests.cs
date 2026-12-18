using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Persistence;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using SkiaSharp;
using Xunit;

namespace AudioNest.Tests;

public sealed class EmptyTimelineVisualTests
{
    [AvaloniaTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void StartupHintRemainsVerticallyCenteredInFirstTrackWhenResized(bool dark, bool extraTracks)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend), new AudioTransport(backend),
            backend, new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
        vm.IsDarkMode = dark;
        if (extraTracks) vm.AddTrack();
        var project = vm.Project;

        var window = new MainWindow(vm) { WindowState = WindowState.Normal, Width = 1280, Height = 800 };
        window.Show();
        try
        {
            var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
            foreach (var height in new[] { 164, 300 })
            {
                vm.SetTrackHeight(vm.Project.Tracks[0].Id, height);
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();

                using var frame = window.CaptureRenderedFrame();
                using var stream = new MemoryStream();
        frame!.Save(stream, PngOptions.Default);
                stream.Position = 0;
                using var pixels = SKBitmap.Decode(stream);
                var origin = canvas.TranslatePoint(default, window)!.Value;

                // Locate rendered hint ink, excluding the background, grid, and playhead.
                var textRows = Enumerable.Range(1, height - 3).Where(y =>
                    Enumerable.Range(24, 300).Any(x =>
                    {
                        var pixel = pixels.GetPixel((int)Math.Round((origin.X + x) * window.RenderScaling),
                            (int)Math.Round((origin.Y + y) * window.RenderScaling));
                        return dark ? pixel.Red > 120 : pixel.Red < 160;
                    })).ToArray();

                Assert.NotEmpty(textRows);
                var center = (textRows[0] + textRows[^1]) / 2d;
                Assert.InRange(center, height / 2d - 4, height / 2d + 4);
                Assert.Same(project, vm.Project);
            }
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
