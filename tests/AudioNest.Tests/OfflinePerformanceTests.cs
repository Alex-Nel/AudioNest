using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Desktop;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Hardware.SoundFlow;
using AudioNest.Persistence;
using Xunit;

namespace AudioNest.Tests;

public sealed class OfflinePerformanceTests
{
    [Fact]
    public void FixedBakeTransfersOnlyCompleteAudioAndKeepsReservationUntilLastLease()
    {
        using var directory = new TempDirectory();
        var storage = new AudioStorage(directory.Path);
        using var spool = storage.CreateBake(new(48000, 2), 5);
        spool.Append([1, 2, 3, 4]);
        Assert.Throws<InvalidDataException>(() => spool.CompleteBake(default));
        Assert.Throws<InvalidDataException>(() => spool.Append(new float[8]));
        spool.Append([5, 6, 7, 8, 9, 10]);
        spool.Write(2, [-5, -6]);
        using var result = spool.CompleteBake(default);
        Assert.Throws<ObjectDisposedException>(() => spool.Write(0, [0, 0]));
        Assert.Throws<ObjectDisposedException>(() => spool.Append([0, 0]));
        using (AudioBuffer.Retain([result]))
        {
            result.Dispose();
            Assert.Equal(40, storage.ResidentBytes);
            Assert.Equal(-5, result.Sample(2, 0));
            Assert.Equal(10, result.Sample(4, 1));
        }
        Assert.Equal(0, storage.ResidentBytes);
    }

    [Fact]
    public void FixedBakeRejectsInvalidSamplesAndReleasesCancelledWork()
    {
        var storage = new AudioStorage();
        using (var spool = storage.CreateBake(new(48000, 2), 32769))
        {
            spool.Append(new float[65536]);
            spool.Append([1, float.PositiveInfinity]);
            Assert.Throws<InvalidDataException>(() => spool.CompleteBake(default));
            Assert.Throws<OperationCanceledException>(() => spool.CompleteBake(new CancellationToken(true)));
        }
        Assert.Equal(0, storage.ResidentBytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1 << 20)]
    public void PrivateBakeValidatesSamplesWithoutBuildingWaveforms(int limit)
    {
        using var dir = new TempDirectory();
        var storage = new AudioStorage(dir.Path, limit);
        using (var spool = storage.Create(new(48000, 2), 20000))
        {
            spool.Append(new float[40000]);
            using var buffer = spool.CompleteBake(default);
            Assert.Equal(0, buffer.Sample(19999, 1));
            Assert.Throws<InvalidOperationException>(() => buffer.Peak(0, 10));
            if (buffer.Source is DiskPcm pcm)
                Assert.Equal(pcm.DataEnd, RandomAccess.GetLength(pcm.File));
        }
        using (var spool = storage.Create(new(48000, 2), 20000))
        {
            spool.Append(new float[39998]);
            spool.Append([0, float.NaN]);
            Assert.Throws<InvalidDataException>(() => spool.CompleteBake(default));
        }
        Assert.Equal(0, storage.ResidentBytes);
        Assert.Empty(Directory.EnumerateFiles(dir.Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DiskFramePagesMatchResidentPeaksAndReuseAdjacentQueries(bool mono)
    {
        using var dir = new TempDirectory();
        var storage = new AudioStorage(dir.Path, 0);
        var samples = Enumerable.Range(0, 2 * 1013).Select(i => MathF.Sin(i * .4f)).ToArray();
        using var memory = new AudioBuffer(new DecodedAudio(new(48000, 2), samples));
        using var spool = storage.Create(memory.Format, memory.FrameCount);
        spool.Append(samples);
        using var disk = spool.Complete();
        var actual = new WavePeak[1000];
        var expected = new WavePeak[1000];
        memory.Waveform.ReadFrames(13, expected, mono);
        disk.Waveform.ReadFrames(13, actual, mono);
        Assert.True(SpinWait.SpinUntil(() => storage.Tiles.Revision >= 4, 5000));
        disk.Waveform.ReadFrames(13, actual, mono);
        Assert.Equal(expected, actual);
        Assert.Equal(4, storage.Tiles.Revision);
    }

    [Fact]
    public async Task MultiImportPreservesPickerOrderSharesSourcesAndUndoesAsOneEdit()
    {
        using var dir = new TempDirectory();
        using var backend = new FakeBackend();
        using var codecs = new SoundFlowBackend();
        var workspace = Path.Combine(dir.Path, "originals");
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(codecs),
            new AudioTransport(backend), backend, new JsonProjectStore(), workspace);
        var first = TestProjects.WriteWave(dir.Path, 12000);
        var copy = Path.Combine(dir.Path, "again.wav");
        File.Copy(first, copy);
        var second = TestProjects.WriteWave(Path.Combine(dir.Path, "other"), 9000);
        vm.Seek(57);
        await vm.ImportFilesAsync([first, second, copy]);
        var track = Assert.Single(vm.Project.Tracks);
        Assert.Equal(new long[] { 57, 12057, 21057 }, track.Clips.Select(c => c.Start));
        Assert.Equal(track.Clips[0].AssetId, track.Clips[2].AssetId);
        Assert.Equal("again", track.Clips[2].Name);
        Assert.Equal(2, vm.Project.Assets.Length);
        Assert.Equal(2, Directory.GetFiles(workspace).Length);
        vm.Undo();
        Assert.Empty(vm.Project.Assets);
        vm.Redo();
        Assert.Equal(track, Assert.Single(vm.Project.Tracks));
    }

    [Fact]
    public async Task ConcurrentDecodersJoinAndReleaseBuffersWhenOneFileFails()
    {
        if (OfflineWork.Width < 2) return;
        using var dir = new TempDirectory();
        using var entered = new CountdownEvent(2);
        var decoder = new BatchDecoder(entered);
        var storage = new AudioStorage(dir.Path, 0);
        using var library = new AudioLibrary(decoder, storage);
        await Assert.ThrowsAsync<InvalidDataException>(() => library.StageImportsAsync(
            [(Guid.NewGuid(), "first"), (Guid.NewGuid(), "second")], new(48000, 2), default, null));
        Assert.Equal(0, decoder.Active);
        Assert.Equal(0, storage.LiveBuffers);
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    private sealed class BatchDecoder(CountdownEvent entered) : IAudioDecoder
    {
        public bool SupportsParallelDecoding => true;
        public int Active;

        public DecodedAudio Decode(string path, PcmFormat targetFormat, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Active);
            try
            {
                entered.Signal();
                if (!entered.Wait(5000, cancellationToken)) throw new TimeoutException("Decoders did not overlap.");
                if (path == "second") throw new InvalidDataException();
                return new(targetFormat, new float[1024]);
            }
            finally { Interlocked.Decrement(ref Active); }
        }
    }

    [Fact]
    public async Task FailedBatchLeavesNoCopiesOrPartialProject()
    {
        using var dir = new TempDirectory();
        using var backend = new FakeBackend();
        var workspace = Path.Combine(dir.Path, "workspace");
        var storage = new AudioStorage(Path.Combine(dir.Path, "pcm"), 0);
        using var vm = new MainViewModel(new ProjectSession(), new AudioLibrary(backend, storage),
            new AudioTransport(backend), backend, new JsonProjectStore(), workspace);
        var first = TestProjects.WriteWave(dir.Path, 100);
        var second = TestProjects.WriteWave(Path.Combine(dir.Path, "other"), 110);
        backend.DecodeAudio = (_, format) => backend.DecodeCalls == 1 ? new(format, new float[200]) :
            throw new InvalidDataException("bad second file");
        var before = vm.Project;
        await vm.ImportFilesAsync([first, second]);
        Assert.Same(before, vm.Project);
        Assert.Equal(0, storage.LiveBuffers);
        Assert.Empty(Directory.GetFiles(workspace));
        Assert.True(File.Exists(first) && File.Exists(second));
    }
}
