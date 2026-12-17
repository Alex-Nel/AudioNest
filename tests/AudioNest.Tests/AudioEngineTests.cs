using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;
using Xunit;

namespace AudioNest.Tests;

public sealed class AudioEngineTests
{
    [Fact]
    public async Task FailedFinalizationRetainsLossUntilTheNextRecording()
    {
        using var temp = new TempDirectory();
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        engine.Recording.Start(temp.Path, Guid.NewGuid(), new(48000, 2), null);
        backend.Recording!.Writer = new(12, 3, false);
        backend.Recording.StopError = new IOException("Could not finalize");
        await Assert.ThrowsAsync<IOException>(() => engine.Recording.StopAsync());
        Assert.Equal(RecordingStatus.Idle, engine.Recording.State.Status);
        Assert.Equal(new WriterMetrics(0, 15, true), engine.Diagnostics.Snapshot().Writer);
        engine.Recording.Start(temp.Path, Guid.NewGuid(), new(48000, 2), null);
        Assert.Equal(default, engine.Diagnostics.Snapshot().Writer);
        await engine.Recording.StopAsync();
        Assert.Equal(default, engine.Diagnostics.Snapshot().Writer);
    }

    // A non-array source with different availability for real-time and exact reads.
    private sealed class Source : IAudioSource, IRealtimeAudioReader, IOfflineAudioReader, IWaveform
    {
        public PcmFormat Format => new(48000, 2);
        public long FrameCount => (long)int.MaxValue + 10000;
        public IRealtimeAudioReader Realtime => this;
        public IOfflineAudioReader Offline => this;
        public long MissingAt = long.MaxValue;
        public bool FailOffline;
        public bool Impulse;
        public int OfflineReads;
        public int LiveReads;
        public int Reservations;
        public long FirstFrame = -1;
        public int LargestBlock;
        public CancellationToken LastToken;

        public bool TryReserve(long startFrame, int frames)
        {
            if (startFrame + frames > MissingAt) return false;
            Reservations++;
            return true;
        }

        public void Release(long startFrame, int frames) => Reservations--;

        public bool TryRead(long startFrame, Span<float> destination)
        {
            if (LiveReads++ == 0) FirstFrame = startFrame;
            LargestBlock = Math.Max(LargestBlock, destination.Length / 2);
            if (Impulse)
            {
                destination.Clear();
                if (startFrame == 0) destination[0] = destination[1] = 0.75f;
            }
            else destination.Fill(0.25f);
            return startFrame + destination.Length / 2 <= MissingAt;
        }

        public void Read(long startFrame, Span<float> destination, CancellationToken cancellationToken)
        {
            OfflineReads++;
            LastToken = cancellationToken;
            if (FailOffline) throw new IOException("Offline read failed");
            destination.Fill(0.25f);
        }

        public WavePeak Peak(long from, long to, bool mono = false) => new(0, 0.25f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LateMissPreservesEchoAcrossRetryAndLiveHandoff(bool mono)
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var project = TestProjects.Create(4800);
        var track = project.Tracks[0];
        project = project with { Tracks = [track with { Effects = [new(EffectKind.Echo, 10, Feedback: 0, Mix: 1)] }] };
        var source = new Source { Impulse = true };
        engine.Media.Add(TestProjects.AssetId, new(source, source));
        engine.Devices.SetOutput(null, mono);
        engine.Publish(engine.Prepare(project), live: false);
        engine.Transport.Play();
        var output = backend.Output!;
        output.Pull(240);
        source.MissingAt = 240 + 1024;
        Assert.All(output.Pull(1537), s => Assert.Equal(0f, s));
        Assert.Equal(240, engine.Transport.Position);
        engine.Preview(project);
        Assert.All(output.Pull(1537), s => Assert.Equal(0f, s));
        source.MissingAt = long.MaxValue;
        var retry = output.Pull(1537);
        Assert.Equal(0.75f, retry[240 * (mono ? 1 : 2)]);
        Assert.Equal(1777, engine.Transport.Position);
        Assert.Equal(0, source.OfflineReads);
    }

    [Fact]
    public void LateVoiceMissReleasesEarlierReservationsBeforeRetry()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var source = new Source { MissingAt = 64 };
        engine.Media.Add(TestProjects.AssetId, new(source, source));
        var project = TestProjects.Create(256);
        var track = project.Tracks[0];
        var first = track.Clips[0] with { Length = 64 };
        var second = first with { Id = Guid.NewGuid(), SourceOffset = 64 };
        project = project with { Tracks = [track with { Clips = [first, second], Effects = [new(EffectKind.Gain, 1)] }] };
        engine.Publish(engine.Prepare(project), false);
        engine.Transport.Play();
        var output = backend.Output!;
        Assert.All(output.Pull(64), sample => Assert.Equal(0, sample));
        Assert.Equal(0, source.LiveReads);
        Assert.Equal(0, source.Reservations);
        source.MissingAt = long.MaxValue;
        Assert.All(output.Pull(64), sample => Assert.Equal(0.5f, sample));
        Assert.Equal(0, source.Reservations);
    }

    [Fact]
    [Trait("Category", "AudioAllocation")]
    public void RepeatedReservationMissAndRetryDoNotAllocateInCallback()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var project = TestProjects.Create(480000);
        project = project with { Tracks = [project.Tracks[0] with { Effects = [new(EffectKind.Echo, 10)] }] };
        var source = new Source();
        engine.Media.Add(TestProjects.AssetId, new(source, source));
        engine.Publish(engine.Prepare(project), false);
        engine.Transport.Play();
        var output = backend.Output!;
        var samples = new float[3072];
        void Retry()
        {
            source.MissingAt = engine.Transport.Position + 1024;
            output.Pull(samples);
            source.MissingAt = long.MaxValue;
            output.Pull(samples);
        }
        Retry();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++) Retry();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(21 * 1536, engine.Transport.Position);
    }

    [Fact]
    public void MarkSavedUpdatesDirtyStateWithoutReplacingLiveOutput()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer());
        history.Open(TestProjects.Create());
        session.Edit("Gain", p => ProjectEdits.UpdateTrack(p, p.Tracks[0].Id, t => t with { Volume = 0.5f }));
        engine.Transport.Play();
        var output = backend.Output!;
        output.Pull(2);
        history.MarkSaved();
        Assert.False(history.IsDirty);
        Assert.True(engine.Transport.IsPlaying);
        Assert.Equal(0.125f, output.Pull(1)[0]);
        Assert.Equal(3, engine.Transport.Position);
        Assert.Equal(0, output.Stops);
    }

    private sealed class FailingRelease : IAudioOutputFactory, IAudioOutput
    {
        public IAudioOutput OpenOutput(PcmFormat format, RenderAudio render, string? deviceId = null) => this;
        public void Start() { }
        public void Stop() { }
        public void Dispose() => throw new IOException("Device release failed");
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("undo")]
    [InlineData("redo")]
    [InlineData("open")]
    public async Task DeviceReleaseFailureLeavesHistoryGraphAndMediaTogether(string operation)
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend, transport: new AudioTransport(new FailingRelease()));
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        var original = TestProjects.Buffer();
        engine.Media.Add(TestProjects.AssetId, original);
        history.Open(TestProjects.Create());
        session.Edit("Trim", p => ProjectEdits.UpdateClip(p, p.Tracks[0].Clips[0].Id, c => c with { Length = 5 }));
        if (operation == "redo") session.RestoreHistory(false);
        var before = (history.Project, history.UndoProject, history.RedoProject, history.IsDirty);
        engine.Transport.Play();
        if (operation == "open")
            await Assert.ThrowsAsync<IOException>(() => session.OpenAsync(TestProjects.Create(), () => Assert.Fail("Open committed")));
        else if (operation == "edit")
            Assert.Throws<IOException>(() => session.Edit("Delete", p => ProjectEdits.DeleteTrack(p, p.Tracks[0].Id)));
        else
            Assert.Throws<IOException>(() => session.RestoreHistory(operation == "redo"));
        Assert.Equal(before, (history.Project, history.UndoProject, history.RedoProject, history.IsDirty));
        Assert.Equal(before.Project.Duration, engine.State.Transport.Duration);
        Assert.Same(original, engine.Media[TestProjects.AssetId, original.Format]);
    }

    [Fact]
    public async Task RetainedServicesEnforceRecordingAndDisposalWithoutViewModel()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var project = TestProjects.Create();
        engine.Media.Add(TestProjects.AssetId, TestProjects.Buffer());
        engine.Publish(engine.Prepare(project), false);
        var transport = engine.Transport;
        var capture = engine.Recording;
        void Record() => capture.Start(directory.Path, project.Tracks[0].Id, new(48000, 2), null);
        Record();
        Assert.Throws<InvalidOperationException>(transport.Play);
        Assert.Throws<InvalidOperationException>(() => transport.Seek(2));
        Assert.Throws<InvalidOperationException>(() => engine.Devices.SetOutput(null, true));
        Assert.Throws<InvalidOperationException>(() => engine.Preview(project));
        Assert.Equal(0, backend.OutputOpens);
        await capture.StopAsync();
        transport.Play();
        Assert.True(transport.IsPlaying);
        engine.Dispose();
        Assert.Throws<ObjectDisposedException>(transport.Play);
        Assert.Throws<ObjectDisposedException>(Record);
        Assert.Equal(1, backend.RecordingStops);
        Assert.Single(Directory.GetFiles(directory.Path));
    }

    private sealed class CancelDuringFlush(CancellationTokenSource stop) : IAudioEncoderFactory, IAudioFileEncoder
    {
        public IAudioFileEncoder OpenEncoder(string path, PcmFormat format, AudioFileFormat fileFormat)
        {
            File.WriteAllText(path, "replacement");
            return this;
        }
        public void Write(Span<float> samples) { }
        public void Dispose() => stop.Cancel();
    }

    [Fact]
    public void CancellationDuringFinalizationDoesNotReplaceDestination()
    {
        using var directory = new TempDirectory();
        using var stop = new CancellationTokenSource();
        var path = Path.Combine(directory.Path, "existing.mp3");
        File.WriteAllText(path, "original");
        var plan = new RenderPlan(TestProjects.Create(), _ => TestProjects.Buffer());
        Assert.Throws<OperationCanceledException>(() =>
            AudioExporter.Export(plan, path, AudioFileFormat.Mp3, new CancelDuringFlush(stop), stop.Token));
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(directory.Path));
    }

    [Fact]
    public async Task ClipboardRetainsOriginalAcrossOpenWithMatchingMetadataAndDifferentAudio()
    {
        using var backend = new FakeBackend { DecodeAudio = (_, format) => new(format, new float[20]) };
        using var engine = new AudioEngine(backend);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        var project = TestProjects.Create();
        var original = TestProjects.Buffer();
        engine.Media.Add(TestProjects.AssetId, original);
        history.Open(project);
        var clipboard = session.Copy(new HashSet<Guid> { project.Tracks[0].Clips[0].Id });
        await session.OpenAsync(project, () => { });
        session.Paste(clipboard, 0, 10);
        var pasted = history.Project.Tracks[0].Clips[1];
        Assert.NotEqual(TestProjects.AssetId, pasted.AssetId);
        Assert.Same(original, engine.Media[pasted.AssetId, original.Format]);
        engine.Transport.Play();
        var samples = backend.Output!.Pull(20);
        Assert.All(samples[..20], sample => Assert.Equal(0, sample));
        Assert.All(samples[20..], sample => Assert.Equal(0.25f, sample));
    }

    [Fact]
    public async Task NewerImportCancelsAnOlderDecodeBeforeItCanPublish()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        session.New();
        var track = history.Project.Tracks[0].Id;
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.DecodeAudio = (path, format) =>
        {
            if (path == "first.wav")
            {
                entered.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            return new(format, new float[20]);
        };
        var first = session.ImportAsync("first.wav", track, 0, "first");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var next = session.ImportAsync("next.wav", track, 0, "next");
        release.Set();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await next;
        Assert.Equal("next.wav", Assert.Single(history.Project.Assets).Path);
    }

    [Fact]
    public async Task UndoBackToSameSnapshotCannotReviveStaleImport()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        session.New();
        var initial = history.Project;
        using var release = new ManualResetEventSlim();
        backend.DecodeAudio = (_, format) =>
        {
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return new(format, new float[20]);
        };
        var pending = session.ImportAsync("first.wav", initial.Tracks[0].Id, 0, "first");
        session.Edit("Track", ProjectEdits.AddTrack);
        session.RestoreHistory(false);
        release.Set();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.Same(initial, history.Project);
        Assert.True(history.CanRedo);
        Assert.Empty(history.Project.Assets);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UnavailableSecondBlockSilencesWholeCallbackAndRetriesSameLongFrame(bool mono)
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var source = new Source();
        var project = TestProjects.Create(source.FrameCount);
        var start = (long)int.MaxValue + 37;
        source.MissingAt = start + 1024;
        engine.Media.Add(TestProjects.AssetId, new(source, source));
        engine.Devices.SetOutput(null, mono);
        engine.Publish(engine.Prepare(project), live: false);
        engine.Transport.Seek(start);
        engine.Transport.Play();
        var output = backend.Output!;
        Assert.All(output.Pull(1537), sample => Assert.Equal(0, sample));
        Assert.True(engine.State.Transport.WaitingForAudio);
        Assert.Equal(start, engine.State.Transport.Position);
        Assert.Equal(start, source.FirstFrame);
        Assert.Equal(0, engine.Transport.ReadOutputPeak());
        source.MissingAt = long.MaxValue;
        Assert.All(output.Pull(1537), sample => Assert.Equal(0.25f, sample));
        Assert.Equal(start + 1537, engine.State.Transport.Position);
        Assert.False(engine.State.Transport.WaitingForAudio);
        Assert.Equal(0, source.OfflineReads);
        Assert.Equal(4, source.LiveReads);
        Assert.Equal(1024, source.LargestBlock);
    }

    [Fact]
    public void FailedAnalysisLeavesLiveGraphHistoryAndWaveformIntact()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        var source = new Source { FailOffline = true };
        engine.Media.Add(TestProjects.AssetId, new(source, source));
        var project = TestProjects.Create(5000);
        history.Open(project);
        engine.Transport.Play();
        backend.Output!.Pull(77);
        var track = project.Tracks[0];
        Assert.Throws<IOException>(() => session.Edit("Normalize", p => ProjectEdits.UpdateTrack(p, track.Id,
            t => t with { Effects = [new(EffectKind.Normalizer, 0.5f)] }), keepPlaying: true));
        Assert.Same(project, history.Project);
        Assert.False(history.CanUndo);
        Assert.False(history.IsDirty);
        Assert.Equal(new WavePeak(0, 0.25f), engine.Waveforms.GetWaveform(TestProjects.AssetId, source.Format).Peak(0, 10));
        Assert.Equal(1, source.OfflineReads);
        Assert.True(engine.State.Transport.IsPlaying);
        Assert.Equal(0.25f, backend.Output.Pull(1)[0]);
        Assert.Equal(78, engine.State.Transport.Position);
    }

    private sealed class CancelOnProgress(CancellationTokenSource stop) : IProgress<double>
    {
        public double Value { get; private set; }
        public void Report(double value)
        {
            Value = value;
            stop.Cancel();
        }
    }

    [Fact]
    public async Task CancelledExportUsesExactBlocksAndKeepsDestinationAndPlayback()
    {
        using var directory = new TempDirectory();
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var source = new Source { MissingAt = 0 };
        engine.Media.Add(TestProjects.AssetId, new(source, source));
        var project = TestProjects.Create(8192);
        engine.Publish(engine.Prepare(project), live: false);
        engine.Transport.Seek(13);
        engine.Transport.Play();
        var path = Path.Combine(directory.Path, "existing.wav");
        await File.WriteAllTextAsync(path, "original");
        using var stop = new CancellationTokenSource();
        var progress = new CancelOnProgress(stop);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.Export.ExportAsync(project, path, AudioFileFormat.Wav, stop.Token, progress));
        Assert.Equal(0.5, progress.Value);
        Assert.Equal(stop.Token, source.LastToken);
        Assert.Equal(4, source.OfflineReads);
        Assert.Equal(0, source.LiveReads);
        Assert.Single(Directory.GetFiles(directory.Path));
        Assert.Equal("original", await File.ReadAllTextAsync(path));
        Assert.True(engine.State.Transport.IsPlaying);
        Assert.Equal(13, engine.State.Transport.Position);
    }

    [Fact]
    public async Task CancelledOpenDoesNotReplaceMediaWithCollidingAssetIds()
    {
        using var backend = new FakeBackend();
        using var engine = new AudioEngine(backend);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        var original = TestProjects.Buffer();
        engine.Media.Add(TestProjects.AssetId, original);
        var project = TestProjects.Create();
        history.Open(project);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.OpenAsync(
            TestProjects.Create(), () => Assert.Fail("Open should not commit"), stop.Token, new CancelOnProgress(stop)));
        Assert.Same(project, history.Project);
        Assert.Same(original, engine.Media[TestProjects.AssetId, original.Format]);
        Assert.Equal(1, backend.DecodeCalls);
    }

    [Fact]
    public async Task FailedImportIntoEmptyProjectDoesNotLeaveAnUndoableTrack()
    {
        using var backend = new FakeBackend { FailDecode = true };
        using var engine = new AudioEngine(backend);
        var history = new ProjectSession();
        using var session = new ProjectAudioSession(history, engine);
        await Assert.ThrowsAsync<InvalidDataException>(() => session.ImportAsync("source.wav", null, 0, "take"));
        Assert.Empty(history.Project.Tracks);
        Assert.False(history.CanUndo);
        Assert.False(history.IsDirty);
    }
}
