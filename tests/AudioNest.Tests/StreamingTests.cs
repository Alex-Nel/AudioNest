using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Desktop;
using AudioNest.Hardware;
using AudioNest.Hardware.SoundFlow;
using AudioNest.Persistence;
using AudioNest.Plugins;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Xunit;

namespace AudioNest.Tests;

public sealed class StreamingTests
{
    private static float[] Signal(int frames) => Enumerable.Range(0, frames * 2)
        .Select(i => 0.3f * MathF.Sin(i * 0.071f)).ToArray();

    private static void Pull(AudioTransport transport, FakeBackend backend, float[] samples)
    {
        var before = transport.Position;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            backend.Output!.Pull(samples);
            if (transport.State.ReadError is { } error) throw error;
            return before != transport.Position;
        }, TimeSpan.FromSeconds(5)), $"No playback at {before}");
    }

    private sealed class ControlledSource(long frames, float sample) : IAudioSource, IOfflineAudioReader, IWaveform, IDisposable
    {
        public readonly ManualResetEventSlim Reading = new();
        public readonly ManualResetEventSlim Continue = new();
        public bool Fail;
        public int ReaderThread;
        public long FirstPage = -1;
        public PcmFormat Format => new(48000, 2);
        public long FrameCount => frames;
        public IRealtimeAudioReader Realtime => new PageReader(this);
        public IOfflineAudioReader Offline => this;
        public WavePeak Peak(long from, long to, bool mono = false) => default;
        public void Read(long startFrame, Span<float> destination, CancellationToken cancellationToken = default)
        {
            ReaderThread = Environment.CurrentManagedThreadId;
            Interlocked.CompareExchange(ref FirstPage, startFrame, -1);
            Reading.Set();
            if (!Continue.Wait(5000, cancellationToken)) throw new TimeoutException();
            if (Fail) throw new IOException("Injected cache failure.");
            destination.Fill(sample);
        }
        public void Dispose()
        {
            Reading.Dispose();
            Continue.Dispose();
        }
    }

    private sealed class VisiblePeaks : IWaveform
    {
        public readonly List<(long From, long To)> Requests = [];
        public WavePeak Peak(long from, long to, bool mono = false)
        {
            Requests.Add((from, to));
            return new(-.25f, .25f);
        }
    }

    [AvaloniaFact]
    public void MaximumZoomRequestsOnlyVisibleFramesAtTheEndOfALongSource()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var source = new ControlledSource(13L * 3600 * 48000, .25f);
        var peaks = new VisiblePeaks();
        var session = new ProjectSession();
        var library = new AudioLibrary(backend);
        using var vm = new MainViewModel(session, library, new AudioTransport(backend), backend,
            new JsonProjectStore(), directory.Path);
        library.Add(TestProjects.AssetId, new AudioBuffer(source, peaks));
        session.Open(TestProjects.Create(source.FrameCount));
        var window = new MainWindow(vm) { WindowState = WindowState.Normal };
        window.Show();
        vm.Zoom(1000);
        window.UpdateLayout();
        var scroll = window.FindControl<ScrollViewer>("TimelineScroll")!;
        var first = source.FrameCount - 400;
        scroll.Offset = new Vector(first, 0);
        Dispatcher.UIThread.RunJobs();
        peaks.Requests.Clear();
        var canvas = window.FindControl<TimelineControl>("TimelineClips")!;
        using var bitmap = new RenderTargetBitmap(new PixelSize(1024, 180));
        using (var context = bitmap.CreateDrawingContext()) canvas.Render(context);
        window.Close();
        Assert.Equal(400, peaks.Requests.Count);
        Assert.Equal((first, first + 1), peaks.Requests[0]);
        Assert.Equal((source.FrameCount - 1, source.FrameCount), peaks.Requests[^1]);
        Assert.False(source.Reading.IsSet);
    }

    [Fact]
    public async Task StopDetachesBlockedReadButRetainsMediaUntilWorkerExits()
    {
        using var backend = new FakeBackend();
        using var source = new ControlledSource(48000, 0.25f);
        using var transport = new AudioTransport(backend);
        var released = false;
        using var buffer = new AudioBuffer(source, source, () => released = true);
        transport.SetPlan(new RenderPlan(TestProjects.Create(source.FrameCount), _ => buffer));
        buffer.Dispose();
        transport.Play();
        try
        {
            Assert.True(source.Reading.Wait(5000));
            await Task.Run(transport.Stop).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(transport.IsPlaying);
            Assert.False(transport.ReaderCompletion.IsCompleted);
            transport.Dispose();
            Assert.False(released);
        }
        finally { source.Continue.Set(); }
        await transport.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(released);
        Assert.False(backend.Output!.Started);
    }

    [Fact]
    public void DiskPlaybackCountsSilentRemainderAndCanSeekBackIntoAudio()
    {
        using var backend = new FakeBackend();
        using var source = new ControlledSource(100, 0.25f);
        source.Continue.Set();
        using var transport = new AudioTransport(backend) { StopAtProjectEnd = false };
        transport.SetPlan(new RenderPlan(TestProjects.Create(100), _ => new(source, source)));
        transport.Play();
        var samples = new float[256];
        Pull(transport, backend, samples);
        Assert.Equal(128, transport.Position);
        Assert.Equal(0.25f, samples[199]);
        Assert.All(samples[200..], s => Assert.Equal(0, s));
        Pull(transport, backend, samples);
        Assert.All(samples, s => Assert.Equal(0, s));
        Assert.Equal(256, transport.Position);
        transport.Seek(8);
        Pull(transport, backend, samples);
        Assert.Equal(0.25f, samples[0]);
        Assert.Equal(136, transport.Position);
    }

    [Fact]
    public async Task EndOfPlaybackRetiresWorkerAndReplayPrimesAgain()
    {
        using var backend = new FakeBackend();
        using var source = new ControlledSource(128, 0.25f);
        source.Continue.Set();
        using var transport = new AudioTransport(backend);
        transport.SetPlan(new RenderPlan(TestProjects.Create(128), _ => new(source, source)));
        for (var i = 0; i < 2; i++)
        {
            transport.Play();
            Pull(transport, backend, new float[256]);
            Assert.Equal(128, transport.Position);
            Assert.False(transport.IsPlaying);
            await transport.ReaderCompletion.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void BufferFeedbackScalesWithRateAndRecoversAfterAStall()
    {
        var target = new BufferTarget();
        target.Observe(TimeSpan.FromMilliseconds(500), false);
        Assert.Equal(96000, target.Frames(48000));
        target.Observe(TimeSpan.Zero, true);
        Assert.Equal(4 * 192000, target.Frames(192000));
        target.Observe(TimeSpan.FromSeconds(20), true);
        Assert.Equal(4 * 8000, target.Frames(8000));
        for (var i = 0; i < 40; i++) target.Observe(TimeSpan.Zero, false);
        Assert.Equal(48000, target.Frames(48000));
    }

    [Fact]
    public void ImpossibleCacheAllocationFailsBeforeWritingAndLeavesStorageUsable()
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, 0);
        Assert.Throws<IOException>(() => storage.Create(new(48000, 2), 1L << 55));
        Assert.Empty(Directory.GetFiles(temp.Path));
        using var spool = storage.Create(new(48000, 2), 1);
        spool.Append([0.25f, -0.25f]);
        using var buffer = spool.Complete();
        Assert.Equal(-0.25f, buffer.Sample(0, 1));
    }

    [Fact]
    public void SlowLiveReplacementHoldsClockAtOldEndThenResumesAtLargeSourceOffset()
    {
        using var backend = new FakeBackend();
        using var old = new ControlledSource(128, 0.125f);
        const long offset = (long)int.MaxValue + 8200;
        using var next = new ControlledSource(offset + 2048, 0.25f);
        using var transport = new AudioTransport(backend);
        transport.SetPlan(new RenderPlan(TestProjects.Create(128), _ => new(old, old)));
        transport.Play();
        try
        {
            Assert.True(old.Reading.Wait(5000));
            Assert.False(backend.Output!.Started);
            Assert.True(transport.State.WaitingForAudio);
            old.Continue.Set();
            var samples = new float[128];
            Pull(transport, backend, samples);
            var project = TestProjects.Create(next.FrameCount);
            var track = project.Tracks[0];
            var clip = track.Clips[0] with { SourceOffset = offset, Length = 2048 };
            project = project with { Tracks = [track with { Clips = [clip] }] };
            transport.UpdatePlan(new RenderPlan(project, _ => new(next, next)));
            Assert.True(next.Reading.Wait(5000));
            Assert.NotEqual(Environment.CurrentManagedThreadId, next.ReaderThread);
            Assert.True(next.FirstPage > int.MaxValue);
            backend.Output.Pull(samples);
            Assert.Equal(0.125f, samples[0]);
            Assert.True(transport.IsPlaying);
            backend.Output.Pull(samples);
            Assert.All(samples, s => Assert.Equal(0, s));
            Assert.True(transport.State.WaitingForAudio);
            Assert.Equal(128, transport.Position);
            next.Continue.Set();
            Pull(transport, backend, samples);
            Assert.Equal(192, transport.Position);
            Assert.All(samples, s => Assert.Equal(0.25f, s));
        }
        finally { old.Continue.Set(); next.Continue.Set(); }
    }

    [Fact]
    public void SeeksDuringAnOutstandingReadOnlyStartAtTheNewestPosition()
    {
        using var backend = new FakeBackend();
        using var source = new ControlledSource(240000, 0.25f);
        using var transport = new AudioTransport(backend);
        transport.SetPlan(new RenderPlan(TestProjects.Create(source.FrameCount), _ => new(source, source)));
        transport.Play();
        try
        {
            Assert.True(source.Reading.Wait(5000));
            transport.Seek(125000);
            transport.Seek(219999);
            Assert.False(backend.Output!.Started);
            Assert.True(transport.State.WaitingForAudio);
            source.Continue.Set();
            var block = new float[256];
            Pull(transport, backend, block);
            Assert.Equal(220127, transport.Position);
            Assert.All(block, sample => Assert.Equal(0.25f, sample));
        }
        finally { source.Continue.Set(); }
    }

    [Fact]
    public void FailedPrimeDoesNotStartDeviceAndCanBeRetried()
    {
        using var backend = new FakeBackend();
        using var source = new ControlledSource(8193, 0.5f) { Fail = true };
        source.Continue.Set();
        using var transport = new AudioTransport(backend);
        transport.SetPlan(new RenderPlan(TestProjects.Create(source.FrameCount), _ => new(source, source)));
        transport.Play();
        Assert.True(SpinWait.SpinUntil(() => !transport.IsPlaying, 5000));
        Assert.IsType<IOException>(transport.State.ReadError);
        Assert.False(backend.Output!.Started);
        Assert.Equal(0, transport.Position);
        source.Fail = false;
        transport.Play();
        Pull(transport, backend, new float[512]);
        Assert.Null(transport.State.ReadError);
    }

    [Fact]
    public void MemoryPressureSpillsAndCacheCleanupRespectsLiveEditorsAndForeignFiles()
    {
        using var temp = new TempDirectory();
        var foreign = Path.Combine(temp.Path, $"an-{Guid.NewGuid():N}.pcm");
        File.WriteAllText(foreign, "original");
        var storage = new AudioStorage(temp.Path, 65536, 131072);
        var format = new PcmFormat(48000, 2);
        var block = Signal(8192);
        using var first = storage.Create(format);
        first.Append(block);
        using var ram = first.Complete();
        using var second = storage.Create(format);
        second.Append(block);
        using var disk = second.Complete();
        Assert.False(ram.IsDiskBacked);
        Assert.True(disk.IsDiskBacked);
        Assert.Equal(65536, storage.ResidentBytes);
        using (var other = new AudioStorage(temp.Path, 0).Create(format, 1))
            Assert.Equal(block[^1], disk.Sample(8191, 1));
        disk.Dispose();
        ram.Dispose();
        Assert.Equal(0, storage.ResidentBytes);
        Assert.Equal(foreign, Assert.Single(Directory.GetFiles(temp.Path)));
        Assert.Equal("original", File.ReadAllText(foreign));
    }

    [Fact]
    public async Task LongMonoInputResamplesThroughTheFinalFrameAndReleasesTheSpill()
    {
        using var temp = new TempDirectory();
        var source = new float[601 * 8000];
        source[^1] = 0.5f;
        using var library = new AudioLibrary(new Converter(source, new(8000, 1)), new(temp.Path, 0));
        using (var result = await library.DecodeAsync("long", new(11025, 2)))
        {
            Assert.Equal(601 * 11025, result.FrameCount);
            Assert.Equal(0.5f, result.Sample(result.FrameCount - 1, 0));
            Assert.Equal(0.5f, result.Sample(result.FrameCount - 1, 1));
        }
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [AvaloniaFact]
    public async Task DiskBackedEditorCommitsNormalizationAndHistoryAndCancelsWithoutChangingMedia()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend { DecodedFrames = 120001 };
        var cache = Path.Combine(temp.Path, "cache");
        using var library = new AudioLibrary(backend, new(cache, 0));
        using var vm = new MainViewModel(new ProjectSession(), library, new AudioTransport(backend), backend,
            new JsonProjectStore(), Path.Combine(temp.Path, "workspace"));
        await vm.ImportAsync(TestProjects.WriteWave(temp.Path));
        var original = vm.Project;
        var track = original.Tracks[0];
        vm.Select(track.Id, track.Clips[0].Id);
        vm.AddClipEffect(EffectKind.Normalizer);
        Assert.True(vm.IsBusy);
        vm.CancelOperation();
        await Idle();
        Assert.Same(original, vm.Project);
        Assert.Single(Directory.GetFiles(cache));
        vm.AddClipEffect(EffectKind.Normalizer);
        await Idle();
        Assert.Single(vm.Inspector.Effects);
        var normalized = vm.Project;
        vm.Undo();
        await Idle();
        Assert.Same(original, vm.Project);
        vm.Redo();
        await Idle();
        Assert.Same(normalized, vm.Project);
        vm.Copy();
        vm.New();
        vm.Paste();
        await Idle();
        Assert.Single(vm.SelectedClip!.Effects);
        Assert.Single(Directory.GetFiles(cache));

        async Task Idle()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (vm.IsBusy) await Task.Delay(5, limit.Token);
            Assert.DoesNotContain("Error:", vm.Status);
        }
    }

    [Fact]
    public async Task BranchingHistoryRetiresOnlyUnreachableRateVariants()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend { DecodeAudio = (_, format) => new(format, new float[format.SampleRate * 2]) };
        using var library = new AudioLibrary(backend, new(temp.Path, 0));
        using var engine = new AudioEngine(backend, library: library);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        session.New();
        await session.ImportAsync("test.wav", history.Project.Tracks[0].Id, 0, "test");
        await session.ChangeSampleRateAsync(44100);
        session.RestoreHistory(false);
        Assert.Equal(2, Directory.GetFiles(temp.Path).Length);
        session.Edit("branch", p => p with { Name = "Branch" });
        Assert.Single(Directory.GetFiles(temp.Path));
        Assert.True(library.TryGet(history.Project.Assets[0].Id, new(48000, 2), out _));
        session.RestoreHistory(false);
        session.RestoreHistory(false);
        session.Edit("empty branch", p => p with { Name = "Empty" });
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task InvalidCancelledOrUnwritableMediaDoesNotReplaceTheSession()
    {
        using var temp = new TempDirectory();
        var invalid = Signal(18001);
        invalid[^1] = float.NaN;
        using var library = new AudioLibrary(new Converter(invalid, new(48000, 2)), new(temp.Path, 0));
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend, library: library);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        session.New();
        var original = history.Project;
        Task Import(CancellationToken token = default, IProgress<long>? progress = null) =>
            session.ImportAsync("bad", null, 0, "clip", token, progress);
        await Assert.ThrowsAsync<InvalidDataException>(() => Import());
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Import(cancellation.Token, new CancelProgress(cancellation)));
        Assert.Same(original, history.Project);
        Assert.False(history.CanUndo);
        Assert.Empty(Directory.GetFiles(temp.Path));
        var file = Path.Combine(temp.Path, "file");
        File.WriteAllText(file, "locked");
        using var other = new AudioLibrary(backend, new(file, 0));
        await Assert.ThrowsAnyAsync<IOException>(() => other.DecodeAsync("media", new(48000, 2)));
        Assert.Equal("locked", File.ReadAllText(file));
    }

    private sealed class CancelProgress(CancellationTokenSource cancellation) : IProgress<long>
    {
        public void Report(long value) { if (value > 1000) cancellation.Cancel(); }
    }

    [Theory]
    [InlineData(599)]
    [InlineData(600)]
    [InlineData(601)]
    public async Task DesktopImportsTheEntireSourceAcrossTheFormerTenMinuteBoundary(int seconds)
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend { DecodeAudio = (_, format) => new(format, new float[seconds * 8000 * 2]) };
        var audio = DesktopAudio.Create(backend, Path.Combine(temp.Path, "media"));
        using var engine = audio.Engine;
        using var buffer = await engine.Media.DecodeAsync("media", new(8000, 2));
        Assert.True(buffer.IsDiskBacked);
        Assert.Equal(seconds * 8000, buffer.FrameCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "NativeCodec")]
    public async Task ForcedDiskWaveMatchesRamThroughOverlapSeekHandoffEffectsAndEnd(bool mono)
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "original.wav");
        var cache = Path.Combine(temp.Path, "cache");
        const int frames = 321777;
        var project = TestProjects.Create(frames);
        var source = new AudioBuffer(new DecodedAudio(new(48000, 2), Signal(frames)));
        WaveExporter.Export(new RenderPlan(project, _ => source), path);
        using var codec = new SoundFlowBackend();
        using var ram = new AudioLibrary(codec);
        using var disk = new AudioLibrary(codec, new(cache, 65536));
        using var a = await ram.DecodeAsync(path, source.Format);
        using var b = await disk.DecodeAsync(path, source.Format);
        Assert.False(a.IsDiskBacked);
        Assert.True(b.IsDiskBacked);
        Assert.Equal(0, disk.Storage.ResidentBytes);
        Assert.Equal(a.FrameCount, b.FrameCount);
        Assert.Equal(a.Peak(0, frames, true), b.Peak(0, frames, true));
        Assert.True(SpinWait.SpinUntil(() => a.Peak(8173, 8419) == b.Peak(8173, 8419), 5000));
        var track = project.Tracks[0];
        var clip = track.Clips[0];
        project = project with
        {
            Tracks = [track with
            {
                Clips = [clip, clip with { Id = Guid.NewGuid(), Start = 57, SourceOffset = 170507, Length = 94003 }],
                Effects = [new(EffectKind.Echo, 10), new(EffectKind.Normalizer, 0.9f)]
            }]
        };
        using var reference = new RenderPlan(project, _ => a);
        using var actual = new RenderPlan(project, _ => b);
        var expected = new float[frames * 2];
        var offline = new float[frames * 2];
        reference.Render(0, expected);
        actual.Render(0, offline);
        Assert.True(expected.AsSpan().SequenceEqual(offline));
        using var backend = new FakeBackend();
        using var transport = new AudioTransport(backend);
        transport.SetOutputDevice(null, mono);
        transport.SetPlan(new RenderPlan(project, _ => b));
        transport.Play();
        var block = new float[1537 * (mono ? 1 : 2)];
        for (var at = 0; at < frames; at += 1537)
        {
            if (at == 1537 * 10) transport.UpdatePlan(new RenderPlan(project, _ => b));
            Pull(transport, backend, block);
            var count = Math.Min(1537, frames - at);
            if (mono)
            {
                for (var i = 0; i < count; i++)
                    Assert.Equal((expected[(at + i) * 2] + expected[(at + i) * 2 + 1]) / 2, block[i]);
            }
            else Assert.True(expected.AsSpan(at * 2, count * 2).SequenceEqual(block.AsSpan(0, count * 2)));
        }
        Assert.Equal(frames, transport.Position);
        transport.Seek(16382);
        reference.Render(16382, expected.AsSpan(0, 3074));
        transport.Play();
        Pull(transport, backend, block);
        Assert.Equal(mono ? (expected[0] + expected[1]) / 2 : expected[0], block[0]);
        Assert.Equal(17919, transport.Position);
    }

    [Fact]
    public void ShuffledDiskClipsPreserveSummationOrderAcrossOverlapsGapsAndSeeks()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        using var spool = new AudioStorage(temp.Path, 0).Create(new(48000, 2));
        var signal = Signal(4000);
        spool.Append(signal);
        using var buffer = spool.Complete();
        var random = new Random(2718);
        var clips = Enumerable.Range(0, 2048).Select(i => new AudioClip
        {
            AssetId = TestProjects.AssetId,
            Start = i * 113L + (i >= 1024 ? 8000 : 0),
            SourceOffset = random.Next(1000),
            Length = random.Next(1, 3000),
            Volume = 0.17f,
            Pan = -0.25f
        }).OrderBy(_ => random.Next()).ToArray();
        var project = TestProjects.Create(4000) with
        {
            Tracks = [new AudioTrack { Clips = [.. clips], Effects = [new(EffectKind.Gain, 1)] }]
        };
        using var transport = new AudioTransport(backend);
        transport.SetPlan(new RenderPlan(project, _ => buffer));
        var actual = new float[1537 * 2];
        foreach (var start in new[] { 0, 8201, 155000, 120000, 8120, 210030 })
        {
            var expected = new float[actual.Length];
            foreach (var clip in clips)
            {
                for (var f = Math.Max(start, clip.Start); f < Math.Min(start + actual.Length / 2, clip.End); f++)
                {
                    var source = (clip.SourceOffset + f - clip.Start) * 2;
                    expected[(f - start) * 2] += signal[source] * clip.Volume;
                    expected[(f - start) * 2 + 1] += signal[source + 1] * clip.Volume * 0.75f;
                }
            }
            transport.Seek(start);
            transport.Play();
            Pull(transport, backend, actual);
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void ZoomedWaveformReadsMatchRamAcrossWindowAndSourceChanges()
    {
        using var temp = new TempDirectory();
        var storage = new AudioStorage(temp.Path, 0);
        var window = new WaveformReadWindow();
        foreach (var gain in new[] { 1f, -0.25f })
        {
            var samples = Signal(40007).Select(s => s * gain).ToArray();
            using var ram = new AudioBuffer(new DecodedAudio(new(48000, 2), samples));
            using var spool = storage.Create(ram.Format);
            spool.Append(samples);
            using var disk = spool.Complete();
            var waveform = Assert.IsType<DiskWaveform>(disk.Waveform);
            foreach (var width in new[] { 7, 960, 2048, 8193 })
                for (var from = 3; from < ram.FrameCount; from += width)
                {
                    var to = Math.Min(ram.FrameCount, from + width + 1);
                    Assert.Equal(ram.Peak(from, to, true), waveform.Measure(from, to, true, window));
                    Assert.Equal(ram.Peak(from, to), waveform.Measure(from, to, false, window));
                }
        }
    }

    [Fact]
    public void ShortAnalysesShareOneBudgetAcrossClipsTracksAndEffectSlots()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend, library: new AudioLibrary(backend, new(temp.Path, 200 * 8)));
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer(100));
        var project = TestProjects.Create(100);
        var normalizer = new EffectSpec(EffectKind.Normalizer, .9f);
        var clip = project.Tracks[0].Clips[0] with { Effects = [normalizer] };
        var row = project.Tracks[0] with { Clips = [clip, clip with { Id = Guid.NewGuid() }] };
        project = project with { Tracks = [row] };
        Assert.False(engine.NeedsWorker(project));
        var extra = project with { Tracks = [row with { Effects = [normalizer] }] };
        Assert.True(engine.NeedsWorker(extra));
        Assert.True(engine.NeedsWorker(ProjectEdits.UpdateClip(project, clip.Id,
            c => c with { Effects = [normalizer, normalizer] })));
        Assert.False(engine.NeedsWorker(ProjectEdits.UpdateClip(extra, clip.Id, c => c with { Muted = true })));
        engine.Publish(engine.Prepare(project), false);
        Assert.False(engine.NeedsWorker(extra));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NormalizerWorkerDecisionFollowsCachedAudioInputs(bool track)
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend, library: new AudioLibrary(backend, new(temp.Path, 0)));
        using var spool = engine.Media.Storage.Create(new(48000, 2));
        spool.Append(Signal(4000));
        engine.Media.Add(TestProjects.AssetId, spool.Complete());
        var project = TestProjects.Create(4000);
        var row = project.Tracks[0];
        var clip = row.Clips[0];
        var normalizer = new EffectSpec(EffectKind.Normalizer, 0.9f);
        row = track ? row with { Effects = [normalizer] } : row with { Clips = [clip with { Effects = [normalizer] }] };
        project = project with { Tracks = [row] };
        Assert.True(engine.NeedsWorker(project));
        engine.Publish(engine.Prepare(project), false);
        var renamed = project with { Tracks = [row with { Name = "New", Pan = 0.5f }] };
        Assert.False(engine.NeedsWorker(renamed));
        using var plan = engine.Prepare(renamed);
        Assert.Equal(0, plan.NormalizationAnalysisCount);
        var moved = ProjectEdits.SetClipStart(renamed, clip.Id, 5);
        Assert.Equal(track, engine.NeedsWorker(moved));
        Assert.True(engine.NeedsWorker(ProjectEdits.UpdateClip(renamed, clip.Id, c => c with { Volume = 0.4f })));
    }

    [Fact]
    [Trait("Category", "AudioAllocation")]
    public void ResidentDiskPagesDoNotAllocateInTheDeviceCallback()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        using var spool = new AudioStorage(temp.Path, 0).Create(new(48000, 2));
        spool.Append(Signal(65536));
        using var buffer = spool.Complete();
        using var transport = new AudioTransport(backend);
        var project = TestProjects.Create(buffer.FrameCount);
        var clip = project.Tracks[0].Clips[0];
        var clips = Enumerable.Range(0, 2048).Reverse().Select(i =>
            clip with { Id = Guid.NewGuid(), Start = i * 128L, Length = 512 });
        project = project with { Tracks = [new AudioTrack { Clips = [.. clips], Effects = [new(EffectKind.Gain, 1)] }] };
        transport.SetPlan(new RenderPlan(project, _ => buffer));
        transport.Play();
        var block = new float[512];
        Pull(transport, backend, block);
        var output = backend.Output!;
        output.Pull(block);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++) output.Pull(block);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(66 * 256, transport.Position);
    }

    [Fact]
    public async Task ClipboardPlanAndLibraryOwnDistinctLeasesAndCancelledStagesLeaveNoFiles()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        using var library = new AudioLibrary(backend, new(temp.Path, 0));
        using var engine = new AudioEngine(backend, library: library);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        session.New();
        await session.ImportAsync("test.wav", history.Project.Tracks[0].Id, 0, "test");
        using var clipboard = session.Copy(new HashSet<Guid> { history.Project.Tracks[0].Clips[0].Id });
        using var export = engine.Prepare(history.Project);
        session.New();
        session.Paste(clipboard, 0, 0);
        clipboard.Dispose();
        Assert.Single(Directory.GetFiles(temp.Path));
        session.New();
        var samples = new float[20];
        export.Render(0, samples);
        Assert.Contains(samples, s => s != 0);
        export.Dispose();
        Assert.Empty(Directory.GetFiles(temp.Path));
        await Assert.ThrowsAsync<InvalidDataException>(() => session.OpenAsync(TestProjects.Create(23), () => { }));
        Assert.Empty(Directory.GetFiles(temp.Path));
    }

    [Theory]
    [InlineData(8000, 1)]
    [InlineData(192000, 2)]
    [Trait("Category", "NativeCodec")]
    public void WriterDrainsCompleteFloatFramesAndStopsAtExplicitByteLimit(int rate, int channels)
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "capture.wav");
        var format = new PcmFormat(rate, channels);
        var samples = Signal(5000);
        const int frames = 4097;
        using (var writer = new TakeWriter(path, format, WaveHeader.TakeBytes + frames * channels * sizeof(float)))
        {
            Assert.Equal(2000, writer.Append(samples.AsSpan(0, 2000)));
            Assert.False(writer.ShouldStop);
            Assert.Equal(frames * channels - 2000, writer.Append(samples.AsSpan(2000)));
            Assert.True(writer.ShouldStop);
            Assert.Equal(0, writer.Append(samples));
        }
        using var backend = new SoundFlowBackend();
        var decoded = backend.Decode(path, format);
        Assert.Equal(frames, decoded.FrameCount);
        Assert.True(samples.AsSpan(0, frames * channels).SequenceEqual(decoded.Samples));
    }

    [Fact]
    public void FailedDrainCountsQueuedAndRejectedFramesOnce()
    {
        using var temp = new TempDirectory();
        using var checking = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var checks = 0;
        using var writer = new TakeWriter(Path.Combine(temp.Path, "take.wav"), new(8000, 2), checkSpace: () =>
        {
            if (++checks == 1) return;
            checking.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            throw new IOException("Disk full");
        });
        writer.Append(new float[16000]);
        Assert.True(checking.Wait(TimeSpan.FromSeconds(5)));
        Assert.Equal(400, writer.Append(new float[400]));
        Assert.Equal(200, writer.Metrics.PendingFrames);
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => writer.ShouldStop, 5000));
        Assert.Equal(0, writer.Append(new float[60]));
        Assert.Equal(new WriterMetrics(0, 230, true), writer.Metrics);
        Assert.Throws<IOException>(writer.Dispose);
        Assert.Equal(new WriterMetrics(0, 230, true), writer.Metrics);
    }

    [Fact]
    public void OverflowFailsTheTakeButKeepsTheAcceptedPrefix()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "take.wav");
        using var writer = new TakeWriter(path, new(8000, 1));
        Assert.Equal(50, writer.Append(new float[50]));
        Assert.Equal(0, writer.Append(new float[16001]));
        Assert.True(writer.Metrics.Failed);
        Assert.Throws<IOException>(writer.Dispose);
        Assert.Equal(new WriterMetrics(0, 16001, true), writer.Metrics);
        Assert.Equal(WaveHeader.TakeBytes + 50 * sizeof(float), new FileInfo(path).Length);
    }

    [Fact]
    [Trait("Category", "NativeCodec")]
    public void LowSpaceDuringCaptureStopsWriterAndPreservesFlushedAudio()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, $"Take-20260901-133000-{Guid.NewGuid():N}.wav");
        var format = new PcmFormat(8000, 2);
        var samples = Signal(8000);
        var checks = 0;
        using var writer = new TakeWriter(path, format, checkSpace: () =>
        {
            if (++checks > 1) throw new IOException("Disk full");
        });
        Assert.Equal(samples.Length, writer.Append(samples));
        Assert.True(SpinWait.SpinUntil(() => writer.ShouldStop, 5000));
        Assert.Equal(0, writer.Append(samples));
        Assert.Contains("Disk full", Assert.Throws<IOException>(writer.Dispose).Message);
        Assert.True(writer.Metrics.Failed);
        Assert.Equal(8000, writer.Metrics.DroppedFrames);
        Assert.Equal(path, Assert.Single(TakeRecovery.Recover(temp.Path)));
        using var backend = new SoundFlowBackend();
        Assert.Equal(samples, backend.Decode(path, format).Samples);
    }

    [Fact]
    [Trait("Category", "NativeCodec")]
    public void RecoveryKeepsOnlyCompleteFramesAndSkipsActiveAndUnmarkedFiles()
    {
        using var temp = new TempDirectory();
        string Take() => Path.Combine(temp.Path, $"Take-20260901-133000-{Guid.NewGuid():N}.wav");
        var path = Take();
        var active = Take();
        var foreign = Take();
        var format = new PcmFormat(48000, 2);
        var samples = Signal(400);
        using (var writer = new TakeWriter(active, format))
        {
            File.Copy(active + ".pending", path + ".pending");
            using (var interrupted = File.Create(path))
            {
                TakeWriter.WriteHeader(interrupted, format, 0);
                interrupted.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()));
                interrupted.Write([1, 2, 3, 4]);
            }
            File.Copy(path, foreign);
            var original = File.ReadAllBytes(foreign);
            Assert.Equal(path, Assert.Single(TakeRecovery.Recover(temp.Path)));
            Assert.True(File.Exists(active + ".pending"));
            Assert.Equal(original, File.ReadAllBytes(foreign));
            Assert.False(File.Exists(path + ".pending"));
            Assert.Empty(TakeRecovery.Recover(temp.Path));
        }
        Assert.False(File.Exists(active + ".pending"));
        Assert.Equal(WaveHeader.TakeBytes + samples.Length * sizeof(float), new FileInfo(path).Length);
        using var backend = new SoundFlowBackend();
        Assert.Equal(samples, backend.Decode(path, format).Samples);
    }

    [Fact]
    public void RecordingOverviewExtendsPastTenMinutesAndKeepsOldSnapshots()
    {
        var preview = new RecordingPreview(new(8000, 1));
        var block = Enumerable.Repeat(-0.25f, 8000).ToArray();
        preview.Append(block);
        var first = preview.Snapshot();
        for (var second = 1; second < 1000; second++)
        {
            if (second == 999) Array.Fill(block, 0.75f);
            preview.Append(block);
            if (second % 10 == 0) preview.Snapshot();
        }
        var final = preview.Snapshot();
        Assert.Equal(40, first.Peaks.Length);
        Assert.Equal(8_000_000, final.Frames);
        Assert.Equal(8_000_000, final.FramesPerPeak * final.Peaks.Length);
        Assert.InRange(final.Peaks.Length, 1, 32768);
        Assert.False(final.PreviewGap);
        Assert.Equal(-0.25f, final.Peaks[0].Minimum);
        Assert.Equal(0.75f, final.Peaks[^1].Maximum);
    }

    [Fact]
    [Trait("Category", "NativeCodec")]
    public async Task LongTakeImportsAsOneEditReopensFromOriginalAndExportsLastFrames()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "long.wav");
        var projectPath = Path.Combine(temp.Path, "session.audionest");
        const int rate = 8000;
        const int frames = 601 * rate;
        var samples = new float[rate * 2];
        samples[^2] = 0.375f;
        samples[^1] = -0.125f;
        using (var writer = new TakeWriter(path, new(rate, 2)))
        {
            for (var i = 0; i < 601; i++)
            {
                // A simulated device produces a full second at a time. Pace it
                // against the writer so the test exercises wraparound, not overflow.
                Assert.True(SpinWait.SpinUntil(() => writer.PendingSamples <= samples.Length, 5000));
                Assert.Equal(samples.Length, writer.Append(samples));
            }
        }
        var workspace = Path.Combine(temp.Path, "media");
        using var backend = new SoundFlowBackend();
        var audio = DesktopAudio.Create(backend, workspace);
        var history = new ProjectSession();
        using var editor = new MainViewModel(history, audio, new JsonProjectStore(), workspace);
        history.Open(ProjectEdits.AddTrack(new AudioProject { SampleRate = rate }, TrackChannelLayout.Mono));
        await editor.ImportAsync(path);
        Assert.DoesNotContain("Error:", editor.Status);
        var asset = Assert.Single(history.Project.Assets);
        Assert.Equal(frames, asset.FrameCount);
        Assert.True(editor.Buffer(asset.Id).IsDiskBacked);
        Assert.Equal(1, audio.Engine.Media.Storage.Cache!.Usage().Entries);
        editor.Undo();
        Assert.Empty(history.Project.Assets);
        editor.Redo();
        await editor.SaveAsync(projectPath);
        editor.New();
        Assert.Equal(0, audio.Engine.Media.Storage.ResidentBytes);
        await editor.OpenAsync(projectPath);
        Assert.DoesNotContain("Error:", editor.Status);
        Assert.Equal(1, audio.Engine.Media.Storage.Cache.Usage().Entries);
        Assert.Equal(new FileInfo(path).Length, new FileInfo(history.Project.Assets[0].Path).Length);
        editor.Edit("Restore stereo", p => ProjectEdits.UpdateTrack(p, p.Tracks[0].Id, t => t with
        {
            Layout = TrackChannelLayout.Stereo,
            Clips = [t.Clips[0] with { SourceOffset = frames - 8, Length = 8 }]
        }));
        var output = Path.Combine(temp.Path, "tail.wav");
        await editor.ExportAsync(output);
        var tail = backend.Decode(output, new(rate, 2));
        Assert.Equal(8, tail.FrameCount);
        Assert.Equal(0.375f, tail.Samples[^2], 4);
        Assert.Equal(-0.125f, tail.Samples[^1], 4);
        Assert.Equal(0, audio.Engine.Media.Storage.ResidentBytes);
        Assert.Equal(frames, backend.Decode(path, new(rate, 2)).FrameCount);
    }

    private sealed class Converter(float[] samples, PcmFormat format) : IAudioDecoderFactory, IAudioDecoder
    {
        public DecodedAudio Decode(string path, PcmFormat targetFormat, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Whole-file decode must not be used.");
        public IAudioFileDecoder OpenDecoder(string path, PcmFormat preferredFormat) => new Decoder(samples, format);

        private sealed class Decoder(float[] samples, PcmFormat format) : IAudioFileDecoder
        {
            private int _at;
            public PcmFormat Format => format;
            public int Read(Span<float> destination, CancellationToken cancellationToken = default)
            {
                var count = Math.Min(samples.Length - _at, 137 * format.Channels);
                samples.AsSpan(_at, count).CopyTo(destination);
                _at += count;
                return count / format.Channels;
            }
            public void Dispose() { }
        }
    }

    [Theory]
    [InlineData(8000, 192000, 1)]
    [InlineData(44100, 48000, 2)]
    [InlineData(192000, 8000, 2)]
    public async Task UnknownLengthFallbackMatchesSoundFlowLinearAcrossOddReads(int from, int to, int channels)
    {
        using var temp = new TempDirectory();
        var source = Signal(17333);
        using var library = new AudioLibrary(new Converter(source, new(from, channels)), new(temp.Path, 0));
        using var result = await library.DecodeAsync("generated", new(to, 2));
        var expected = SoundFlow.Utils.MathHelper.ResampleLinear(source, channels, from, to);
        Assert.Equal(expected.Length / channels, result.FrameCount);
        var actual = new float[result.FrameCount * 2];
        result.Source.Offline.Read(0, actual);
        if (channels == 1) expected = expected.SelectMany(v => new[] { v, v }).ToArray();
        Assert.True(expected.AsSpan().SequenceEqual(actual));
        Assert.Single(Directory.GetFiles(temp.Path));
    }

    private sealed class DoubleGain : IPluginAudioRenderer
    {
        public int Calls;
        public void Process(PluginSpec specification, IPluginAudioStream audio)
        {
            Calls++;
            audio.Transform(block =>
            {
                Assert.InRange(block.Length, 2, 2048);
                foreach (ref var sample in block) sample *= 2;
            });
        }
    }

    [Fact]
    public async Task PluginBakesSpillAndRemainAvailableToDetachedExportAfterNew()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        var renderer = new DoubleGain();
        using var library = new AudioLibrary(backend, new(temp.Path, 0));
        using var engine = new AudioEngine(backend, new PluginRenderCache(renderer), library);
        var project = TestProjects.Create(17413);
        var track = project.Tracks[0];
        var plugin = new EffectSpec(EffectKind.Plugin, 0, Plugin: new(PluginTechnology.Vst3, "gain", "Gain", "Test", ""));
        project = project with
        {
            Tracks = [track with
            {
                Effects = [plugin, new(EffectKind.Normalizer, 0.75f)],
                Clips = [track.Clips[0] with { Effects = [plugin] }]
            }]
        };
        library.Add(TestProjects.AssetId, TestProjects.Buffer(17413, 0.1f));
        engine.Publish(await engine.PrepareAsync(project), false);
        Assert.Equal(1, library.Storage.Checkpoints.Count);
        Assert.Equal(3, Directory.GetFiles(temp.Path).Length); // Clip, track and pre-normalization PCM.
        using var copy = await engine.PrepareAsync(project);
        Assert.Equal(2, renderer.Calls);
        var metrics = engine.Diagnostics.Snapshot();
        Assert.Equal(2, metrics.Bakes);
        Assert.Equal(2, metrics.Reuses);
        engine.Publish(engine.Prepare(new AudioProject()), false);
        var tail = new float[2];
        copy.Render(17412, tail);
        Assert.Equal(0.75f, tail[0], 5);
        copy.Dispose();
        Assert.Equal(0, library.Storage.Checkpoints.Count);
        Assert.Empty(Directory.GetFiles(temp.Path));
    }
}
