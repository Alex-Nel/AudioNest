using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Persistence;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(AudioNest.Tests.TestAppBuilder))]

namespace AudioNest.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public sealed class DesktopTests
{
    private static MainViewModel Create(FakeBackend backend, string workspace) => new(new ProjectSession(),
        new AudioLibrary(backend), new AudioTransport(backend), backend, new JsonProjectStore(), workspace);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdenticalImportsShareOneOriginalAndBufferButCreateIndependentClips(bool disk)
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        var storage = new AudioStorage(Path.Combine(directory.Path, "pcm"), disk ? 0 : 1024 * 1024);
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend, storage),
            new AudioTransport(backend), backend, new JsonProjectStore(), Path.Combine(directory.Path, "workspace"));
        var source = TestProjects.WriteWave(directory.Path);
        var renamed = Path.Combine(directory.Path, "Renamed.wav");
        File.Copy(source, renamed);
        await vm.ImportAsync(source);
        var asset = Assert.Single(vm.Project.Assets);
        var buffer = vm.Buffer(asset.Id);
        Assert.Equal(disk, buffer.IsDiskBacked);
        var first = vm.Project.Tracks[0].Clips[0];
        vm.Edit("Trim", p => ProjectEdits.TrimEnd(p, first.Id, 5));
        vm.Seek(20);
        await vm.ImportAsync(source);
        vm.AddTrack();
        vm.Seek(40);
        await vm.ImportAsync(renamed);

        Assert.Same(asset, Assert.Single(vm.Project.Assets));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(asset.Path)!));
        Assert.Equal(1, backend.DecodeCalls);
        Assert.Equal(1, storage.LiveBuffers);
        var clips = vm.Project.Tracks.SelectMany(t => t.Clips).ToArray();
        Assert.Equal(3, clips.Select(c => c.Id).Distinct().Count());
        Assert.Equal(new long[] { 5, 10, 10 }, clips.Select(c => c.Length));
        Assert.Equal(new long[] { 0, 20, 40 }, clips.Select(c => c.Start));
        Assert.Equal("Renamed", clips[2].Name);
        Assert.All(clips, c => Assert.Same(buffer, vm.Buffer(c.AssetId)));
        vm.Undo();
        Assert.Empty(vm.Project.Tracks[1].Clips);
        vm.Redo();
        Assert.Same(buffer, vm.Buffer(asset.Id));

        var saved = Path.Combine(directory.Path, "session.audionest");
        await vm.SaveAsync(saved);
        await vm.OpenAsync(saved);
        Assert.Equal(2, backend.DecodeCalls);
        await vm.ImportAsync(renamed);
        Assert.Equal(4, vm.Project.Tracks.Sum(t => t.Clips.Length));
        Assert.Single(vm.Project.Assets);
        Assert.Equal(2, backend.DecodeCalls);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(asset.Path)!));
    }

    [Fact]
    public async Task SameNameAndLengthWithDifferentLastBlockPreservesBothOriginals()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, Path.Combine(directory.Path, "workspace"));
        var source = TestProjects.WriteWave(directory.Path, 80000);
        var original = File.ReadAllBytes(source);
        await vm.ImportAsync(source);
        var modified = original.ToArray();
        modified[^1] ^= 1;
        File.WriteAllBytes(source, modified);
        await vm.ImportAsync(source);
        await vm.ImportAsync(source);
        Assert.Equal(2, backend.DecodeCalls);
        Assert.Equal(2, vm.Project.Assets.Length);
        Assert.Equal(original, File.ReadAllBytes(vm.Project.Assets[0].Path));
        Assert.Equal(modified, File.ReadAllBytes(vm.Project.Assets[1].Path));
        Assert.Equal(vm.Project.Assets[1].Id, vm.Project.Tracks[0].Clips[2].AssetId);
    }

    [AvaloniaFact]
    public async Task WindowAndFullEditingWorkflowWorkWithHeadlessBackend()
    {
        using var directory = new TempDirectory();
        var source = TestProjects.WriteWave(directory.Path);
        using var backend = new FakeBackend();
        using var vm = Create(backend, Path.Combine(directory.Path, "workspace"));
        var window = new MainWindow(vm) { WindowState = Avalonia.Controls.WindowState.Normal };
        window.Show();
        Assert.True(window.IsVisible);
        await vm.ImportAsync(source);
        Assert.DoesNotContain("Error:", vm.Status);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using (var frame = window.CaptureRenderedFrame())
        {
            Assert.NotNull(frame);
            Assert.True(frame.PixelSize.Width >= 1000);
        }
        var clip = vm.Project.Tracks[0].Clips[0];
        vm.Select(vm.Project.Tracks[0].Id, clip.Id);
        vm.Seek(5);
        vm.Split();
        Assert.Equal(2, vm.Project.Tracks[0].Clips.Length);
        vm.ApplyGain(-3, false);
        vm.ToggleLimiter(false);
        vm.Undo();
        vm.Redo();
        var path = Path.Combine(directory.Path, "session.audionest");
        await vm.SaveAsync(path);
        Assert.False(vm.IsDirty);
        await vm.ExportAsync(Path.Combine(directory.Path, "mix.wav"));
        Assert.True(File.Exists(Path.Combine(directory.Path, "mix.wav")));
        vm.New();
        await vm.OpenAsync(path);
        Assert.Equal(2, vm.Project.Tracks[0].Clips.Length);
        Assert.False(vm.IsDirty);
        window.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.False(window.IsVisible);
    }

    [AvaloniaFact]
    public async Task FailedOpenPreservesCurrentProjectAndRecordingFinalizesOnce()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var vm = Create(backend, Path.Combine(directory.Path, "workspace"));
        var source = TestProjects.WriteWave(directory.Path);
        await vm.ImportAsync(source);
        var project = vm.Project;
        var path = Path.Combine(directory.Path, "session.audionest");
        await vm.SaveAsync(path);
        backend.FailDecode = true;
        await vm.OpenAsync(path);
        Assert.Same(project, vm.Project);
        Assert.Contains("Error:", vm.Status);
        backend.FailDecode = false;
        vm.Record();
        Assert.True(vm.IsRecording);
        Assert.False(vm.CanEdit);
        vm.AddTrack();
        Assert.Single(vm.Project.Tracks);
        await vm.StopAsync();
        Assert.False(vm.IsRecording);
        Assert.Equal(1, backend.RecordingStops);
        Assert.Equal(2, vm.Project.Tracks[0].Clips.Length);
        await vm.StopAsync();
        Assert.Equal(1, backend.RecordingStops);
    }
}
