using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Hardware;
using AudioNest.Persistence;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Xunit;

namespace AudioNest.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    public void TimingRequestsAreIndependentAndIdempotent()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var metrics = engine.Diagnostics;
        var first = metrics.ObserveTiming();
        var second = metrics.ObserveTiming();
        first.Dispose();
        first.Dispose();
        Assert.True(metrics.TimingEnabled);
        metrics.TimingEnabled = true;
        second.Dispose();
        Assert.True(metrics.TimingEnabled);
        using (metrics.ObserveTiming())
        {
            metrics.TimingEnabled = false;
            Assert.True(metrics.TimingEnabled);
        }
        Assert.False(metrics.TimingEnabled);
    }

    [Fact]
    public void SmallCallbackBudgetsKeepFractionalTicksAcrossSampleRates()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        engine.Diagnostics.TimingEnabled = true;
        var block = new float[2];
        foreach (var rate in new[] { 44100, 192000 })
        {
            var project = TestProjects.Create(4096) with { SampleRate = rate };
            using var buffer = TestProjects.Buffer(4096, sampleRate: rate);
            engine.Publish(new RenderPlan(project, _ => buffer), false, 0);
            engine.Transport.Play();
            for (var i = 0; i < 4096; i++) backend.Output!.Pull(block);
        }
        var metrics = engine.Diagnostics.Snapshot();
        Assert.Equal(8192, metrics.Callbacks);
        Assert.Equal(4096 / 44100d + 4096 / 192000d, metrics.DeviceSeconds, 10);
    }

    private sealed class CancelExport(CancellationTokenSource source) : IProgress<double>
    {
        public void Report(double value) => source.Cancel();
    }

    [Fact]
    public async Task InterruptedExportsPreserveDestinationAndReleaseDetachedPlans()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 48000 };
        var storage = new AudioStorage(temp.Path, 0);
        var library = new AudioLibrary(backend, storage);
        using var engine = new AudioEngine(backend, library: library);
        var project = TestProjects.Create(48000);
        library.Load(TestProjects.AssetId, "existing.wav", project.MixFormat());
        engine.Publish(engine.Prepare(project), false);
        var path = Path.Combine(temp.Path, "existing.wav");
        File.WriteAllText(path, "original");
        var initial = engine.Diagnostics.Snapshot();
        Assert.True(initial.Leases >= 2);
        for (var i = 0; i < 10; i++)
        {
            using var cancel = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.Export.ExportAsync(
                project, path, AudioFileFormat.Wav, cancel.Token, new CancelExport(cancel)));
            Assert.Equal(initial.Leases, engine.Diagnostics.Snapshot().Leases);
            Assert.Equal(0, engine.Diagnostics.Snapshot().Exports);
            Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp"));
            Assert.Equal("original", File.ReadAllText(path));
        }
    }

    [AvaloniaFact]
    public void DiagnosticsAreModelessPrivateAndScopedToTheWindow()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var audio = DesktopAudio.Create(backend, Path.Combine(temp.Path, "PrivateFolder"));
        var history = new ProjectSession();
        using var vm = new MainViewModel(history, audio, new JsonProjectStore());
        history.Open(history.Project with { Name = "PrivateTitle" });
        var window = new MainWindow(vm);
        window.Show();
        var menu = window.FindControl<Menu>("EditorMenuBar")!;
        var view = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "View"));
        var diagnostics = Assert.IsType<MenuItem>(view.Items.Last());
        Assert.Equal("Audio Diagnostics…", diagnostics.Header);
        var command = diagnostics.Command!;
        command.Execute(null);
        command.Execute(null);

        var dialog = Assert.IsType<AudioDiagnosticsWindow>(Assert.Single(window.OwnedWindows));
        Assert.True(window.IsEnabled);
        Assert.True(audio.Engine.Diagnostics.TimingEnabled);
        var report = dialog.ReportText;
        Assert.Contains("PLAYBACK", report);
        Assert.Contains("No playback callbacks", report);
        Assert.Contains("No recording this session", report);
        Assert.DoesNotContain("Private", report);
        audio.Engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(100));
        history.Open(TestProjects.Create(100));
        vm.StartPlayback();
        backend.Output!.Pull(10);
        var reset = dialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Reset counters"));
        reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("No playback callbacks", dialog.ReportText);
        Assert.Contains("Playing", dialog.ReportText);
        Assert.Equal(10, vm.Position);
        Assert.Equal(1, audio.Engine.Diagnostics.Snapshot().Callbacks);
        dialog.Close();
        Assert.False(audio.Engine.Diagnostics.TimingEnabled);
        vm.New();
        window.Close();
    }

    [Fact]
    [Trait("Category", "AudioAllocation")]
    public void TimingDoesNotAllocateOrChangeTheDeviceClock()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(48000));
        engine.Publish(engine.Prepare(TestProjects.Create(48000)), false);
        engine.Transport.Play();
        var block = new float[256];
        var output = backend.Output!;
        output.Pull(block);
        Assert.Equal(0, engine.Diagnostics.Snapshot().Callbacks);
        engine.Diagnostics.TimingEnabled = true;
        output.Pull(block);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 250; i++) output.Pull(block);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        var m = engine.Diagnostics.Snapshot();
        Assert.Equal(251, m.Callbacks);
        Assert.Equal(252 * 128, engine.Transport.Position);
        Assert.Equal(251 * 128 / 48000d, m.DeviceSeconds, 4);
        Assert.Equal(0, m.Underruns);
        Assert.All(block, sample => Assert.Equal(.25f, sample));
    }

    [Fact]
    public async Task DiskPlaybackAndConcurrentExportPreservePolarityAcrossPageEdges()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var storage = new AudioStorage(temp.Path, 0);
        using var engine = new AudioEngine(backend, library: new AudioLibrary(backend, storage));
        const int frames = 40960;
        var project = TestProjects.Create(frames);
        var samples = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            samples[2 * i] = MathF.Sin(i * .031f) * .75f;
            samples[2 * i + 1] = -samples[2 * i];
        }

        using var spool = storage.Create(project.MixFormat());
        spool.Append(samples);
        engine.Media.Add(TestProjects.AssetId, spool.Complete());
        engine.Publish(engine.Prepare(project), false);
        engine.Diagnostics.TimingEnabled = true;
        engine.Transport.Play();
        Assert.True(SpinWait.SpinUntil(() => backend.Output!.Started, 5000));
        var export = engine.Export.ExportAsync(project, Path.Combine(temp.Path, "mix.wav"), AudioFileFormat.Wav);
        var ready = engine.Diagnostics.Snapshot();
        var rendered = new float[samples.Length];
        for (var offset = 0; offset < rendered.Length; offset += 510)
            backend.Output!.Pull(rendered.AsSpan(offset, Math.Min(510, rendered.Length - offset)));
        await export;
        engine.Transport.Stop();
        await ((AudioTransport)engine.Transport).ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(ready.PoolBytes > 0);
        Assert.Equal(frames * 8, ready.ReadBytes);
        Assert.True(ready.ReadSeconds > 0);
        Assert.Equal(frames, ready.BufferedFrames);
        Assert.Equal(0, ready.ResidentBytes);
        Assert.True(samples.AsSpan().SequenceEqual(rendered));
        var m = engine.Diagnostics.Snapshot();
        Assert.Equal(0, m.Underruns);
        Assert.Equal(1, m.Exports);
        Assert.Equal(frames / 48000d, m.ExportAudioSeconds, 5);
        Assert.True(m.ExportSeconds > 0);
        Assert.True(m.ExportRenderSeconds > 0 && m.ExportRenderSeconds <= m.ExportSeconds);
        Assert.Equal(0, m.PoolBytes);
    }
}
