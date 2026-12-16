using AudioNest.Audio;
using AudioNest.Application;
using AudioNest.Desktop;
using AudioNest.Hardware;
using AudioNest.Persistence;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Xunit;

namespace AudioNest.Tests;

public sealed class AudioCacheTests
{
    private static readonly PcmFormat Stereo = new(48000, 2);

    private sealed class CountingCodec : IAudioDecoderFactory, IAudioDecoder
    {
        public int Opens;
        public DecodedAudio Decode(string path, PcmFormat targetFormat, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException();
        public IAudioFileDecoder OpenDecoder(string path, PcmFormat preferredFormat)
        {
            Interlocked.Increment(ref Opens);
            return new Reader(File.ReadAllBytes(path)[0] / 128f);
        }

        private sealed class Reader(float level) : IAudioFileDecoder
        {
            private int _position;
            public PcmFormat Format => Stereo;
            public int Read(Span<float> destination, CancellationToken cancellationToken = default)
            {
                var count = Math.Min(300001 - _position, destination.Length / 2);
                for (var i = 0; i < count; i++)
                {
                    destination[2 * i] = _position++ == 300000 ? 1 : level;
                    destination[2 * i + 1] = -level;
                }
                return count;
            }
            public void Dispose() { }
        }
    }

    private static AudioCache Cache(TempDirectory temp) =>
        new(Path.Combine(temp.Path, "decoded"), Path.Combine(temp.Path, "settings", "limit"));
    private static AudioLibrary Library(TempDirectory temp, CountingCodec codec, AudioCache cache) =>
        new(codec, new AudioStorage(Path.Combine(temp.Path, "scratch"), 0, cache: cache));
    private static string Source(TempDirectory temp, string name, byte value)
    {
        var path = Path.Combine(temp.Path, name + ".wav");
        File.WriteAllBytes(path, [value]);
        return path;
    }

    [Fact]
    public async Task ReopenByContentReusesPcmAndPeaksAndClearPreservesLiveHandles()
    {
        using var temp = new TempDirectory();
        var codec = new CountingCodec();
        var original = Source(temp, "original", 32);
        var copy = Source(temp, "copy", 32);
        using (var first = Library(temp, codec, Cache(temp)))
        using (var buffer = await first.DecodeAsync(original, Stereo))
            Assert.Equal(300001, buffer.FrameCount);
        var cache = Cache(temp);
        Assert.Equal(1, cache.Usage().Entries);
        using var library = Library(temp, codec, cache);
        using var hit = await library.DecodeAsync(copy, Stereo);
        Assert.Equal(1, cache.Hits);
        Assert.Equal(1, cache.Inspect().Entries);
        Assert.Equal(0, cache.Evictions);
        Assert.Equal(1, codec.Opens);
        Assert.Equal(0.25f, hit.Sample(0, 0));
        Assert.Equal(new WavePeak(-0.25f, 1), hit.Peak(0, hit.FrameCount));
        Assert.True(SpinWait.SpinUntil(() => hit.Peak(299999, 300000) == new WavePeak(-0.25f, 0.25f), 5000));
        Assert.Equal(0, cache.Clear().Entries);
        Assert.Equal(1, hit.Sample(300000, 0));
        Assert.Equal(new byte[] { 32 }, File.ReadAllBytes(original));
        using var rebuilt = await library.DecodeAsync(copy, Stereo);
        Assert.Equal(1, cache.Misses);
        Assert.Equal(1, cache.Evictions);
        Assert.Equal(2, codec.Opens);
        Assert.Equal(1, cache.Usage().Entries);
    }

    [Fact]
    public async Task SameSizeReplacementFormatChangeAndCorruptionForceFreshDecode()
    {
        using var temp = new TempDirectory();
        var codec = new CountingCodec();
        var cache = Cache(temp);
        using var library = Library(temp, codec, cache);
        var source = Source(temp, "take", 32);
        var stamp = File.GetLastWriteTimeUtc(source);
        (await library.DecodeAsync(source, Stereo)).Dispose();
        var file = Assert.Single(Directory.GetFiles(cache.DirectoryPath));
        using (var stream = File.OpenWrite(file))
        {
            stream.Position = 100;
            stream.WriteByte(123);
        }
        (await library.DecodeAsync(source, Stereo)).Dispose();
        Assert.Equal(2, codec.Opens);
        Source(temp, "take", 64);
        File.SetLastWriteTimeUtc(source, stamp);
        using var changed = await library.DecodeAsync(source, Stereo);
        Assert.Equal(0.5f, changed.Sample(0, 0));
        using var variant = await library.DecodeAsync(source, new(24000, 1));
        Assert.Equal(150000, variant.FrameCount);
        Assert.Equal(4, codec.Opens);
        File.Delete(source);
        await Assert.ThrowsAsync<FileNotFoundException>(() => library.DecodeAsync(source, Stereo));
    }

    [Fact]
    public async Task LimitEvictsLeastRecentlyUsedSurvivesRestartAndZeroDisablesPersistence()
    {
        using var temp = new TempDirectory();
        var codec = new CountingCodec();
        var cache = Cache(temp);
        using var library = Library(temp, codec, cache);
        var first = Source(temp, "one", 10);
        var second = Source(temp, "two", 20);
        var third = Source(temp, "three", 30);
        (await library.DecodeAsync(first, Stereo)).Dispose();
        var size = cache.Usage().Bytes;
        Assert.True(size > 0);
        cache.SetLimit(size * 2);
        (await library.DecodeAsync(second, Stereo)).Dispose();
        foreach (var file in Directory.GetFiles(cache.DirectoryPath)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-2));
        (await library.DecodeAsync(first, Stereo)).Dispose();
        (await library.DecodeAsync(third, Stereo)).Dispose();
        Assert.Equal(new AudioCacheUsage(size * 2, 2, size * 2), Cache(temp).Usage());
        (await library.DecodeAsync(first, Stereo)).Dispose();
        Assert.Equal(3, codec.Opens);
        (await library.DecodeAsync(second, Stereo)).Dispose();
        Assert.Equal(4, codec.Opens);
        var other = Path.Combine(cache.DirectoryPath, "notes.txt");
        File.WriteAllText(other, "unrelated");
        Assert.Equal(0, cache.SetLimit(0).Bytes);
        Assert.Equal(0, Cache(temp).LimitBytes);
        (await library.DecodeAsync(first, Stereo)).Dispose();
        Assert.Equal(5, codec.Opens);
        Assert.Equal(other, Assert.Single(Directory.GetFiles(cache.DirectoryPath)));
    }

    [Fact]
    public async Task OversizedOrUnavailableCacheFallsBackAndExpiredEntriesAreRemoved()
    {
        using var temp = new TempDirectory();
        var codec = new CountingCodec();
        var cache = Cache(temp);
        var source = Source(temp, "source", 64);
        using var library = Library(temp, codec, cache);
        (await library.DecodeAsync(source, Stereo)).Dispose();
        var path = Assert.Single(Directory.GetFiles(cache.DirectoryPath));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-31));
        var abandoned = Path.Combine(cache.DirectoryPath, $"an-{Guid.NewGuid():N}.part");
        File.WriteAllBytes(abandoned, "ANPCM001"u8.ToArray());
        Assert.Equal(0, Cache(temp).Usage().Entries);
        Assert.Empty(Directory.GetFiles(cache.DirectoryPath));
        cache.SetLimit(100);
        using (var oversized = await library.DecodeAsync(source, Stereo))
        {
            Assert.Equal(0.5f, oversized.Sample(0, 0));
            Assert.Equal(0, cache.Usage().Entries);
        }
        Directory.Delete(cache.DirectoryPath);
        File.WriteAllText(cache.DirectoryPath, "foreign");
        cache.SetLimit(AudioCache.DefaultLimit);
        using var fallback = await library.DecodeAsync(source, Stereo);
        Assert.Equal(1, fallback.Sample(300000, 0));
        Assert.Equal("foreign", File.ReadAllText(cache.DirectoryPath));
    }

    [AvaloniaFact]
    public async Task EditMenuAppliesCacheBudgetAndClearsWithoutChangingProject()
    {
        using var temp = new TempDirectory();
        var workspace = Path.Combine(temp.Path, "Media");
        using var backend = new FakeBackend();
        var audio = DesktopAudio.Create(backend, workspace);
        using var vm = new MainViewModel(new ProjectSession(), audio, new JsonProjectStore(), workspace);
        var cache = audio.Engine.Media.Storage.Cache!;
        using var library = Library(temp, new CountingCodec(), cache);
        (await library.DecodeAsync(Source(temp, "source", 64), Stereo)).Dispose();
        var original = vm.Project;
        var window = new MainWindow(vm);
        window.Show();
        var edit = window.FindControl<Menu>("EditorMenuBar")!.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Edit"));
        edit.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Audio Cache…")).Command!.Execute(null);
        var dialog = Assert.IsType<AudioCacheWindow>(Assert.Single(window.OwnedWindows));
        var apply = dialog.FindControl<Button>("ApplyCacheButton")!;
        var box = dialog.FindControl<TextBox>("LimitBox")!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!apply.IsEnabled) await Task.Delay(5, timeout.Token);
        Assert.Equal("8", box.Text);
        box.Text = "-1";
        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(AudioCache.DefaultLimit, cache.LimitBytes);
        var clear = dialog.FindControl<Button>("ClearCacheButton")!;
        Assert.True(clear.IsEnabled);
        clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (!apply.IsEnabled) await Task.Delay(5, timeout.Token);
        Assert.Equal(0, cache.Usage().Entries);
        box.Text = "3";
        apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        while (dialog.IsVisible) await Task.Delay(5, timeout.Token);
        using var reopened = DesktopAudio.Create(backend, workspace).Engine;
        Assert.Equal(3L << 30, reopened.Media.Storage.Cache!.LimitBytes);
        Assert.Same(original, vm.Project);
        Assert.False(vm.IsDirty);
        window.Close();
    }

    [Fact]
    public async Task ConcurrentImportsPublishOnceAndCancelledImportLeavesNoStagingFile()
    {
        using var temp = new TempDirectory();
        var codec = new CountingCodec();
        var cache = Cache(temp);
        using var library = Library(temp, codec, cache);
        var path = Source(temp, "duplicate", 24);
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            library.DecodeAsync(path, Stereo, cancel.Token, new Cancel(cancel)));
        Assert.Empty(Directory.GetFiles(cache.DirectoryPath));
        var buffers = await Task.WhenAll(library.DecodeAsync(path, Stereo), library.DecodeAsync(path, Stereo));
        foreach (var buffer in buffers)
        {
            Assert.Equal(0.1875f, buffer.Sample(0, 0));
            buffer.Dispose();
        }
        Assert.Single(Directory.GetFiles(cache.DirectoryPath));
    }

    private sealed class Cancel(CancellationTokenSource source) : IProgress<long>
    {
        public void Report(long value) => source.Cancel();
    }

    [Fact]
    public async Task EvictionAndCancellationDoNotInvalidateActiveReadersOrLeakLeases()
    {
        using var temp = new TempDirectory();
        var cache = Cache(temp);
        cache.SetLimit(3L << 20);
        using var library = Library(temp, new CountingCodec(), cache);
        var first = Source(temp, "pinned", 32);
        using (var pinned = await library.DecodeAsync(first, Stereo))
        {
            for (byte i = 1; i <= 8; i++)
            {
                var path = Source(temp, $"pressure-{i}", i);
                using var cancel = new CancellationTokenSource();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    library.DecodeAsync(path, Stereo, cancel.Token, new Cancel(cancel)));
                using var replacement = await library.DecodeAsync(path, Stereo);
                Assert.InRange(cache.Inspect().Bytes, 1, cache.LimitBytes);
                if (i % 2 == 0) cache.Clear();
                Assert.Equal(.25f, pinned.Sample(120000, 0));
                Assert.Equal(1, pinned.Sample(300000, 0));
            }
        }
        Assert.True(cache.Evictions >= 8);
        Assert.Empty(Directory.EnumerateFiles(cache.DirectoryPath));
        Assert.Equal(0, library.Storage.LiveBuffers);
        Assert.Equal(0, library.Storage.Leases);
    }
}
