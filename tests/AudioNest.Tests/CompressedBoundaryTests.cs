using AudioNest.Audio;
using AudioNest.Hardware;
using AudioNest.Hardware.SoundFlow;
using Xunit;

namespace AudioNest.Tests;

public sealed class CompressedBoundaryTests
{
    [Fact]
    public void OversizedFlacRejectedBeforeRenderingOrReplacingDestination()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "existing.flac");
        File.WriteAllText(path, "original");
        using var buffer = TestProjects.Buffer(1);
        using var plan = new RenderPlan(TestProjects.Create(1, 1L << 36), _ => buffer);
        using var backend = new FakeBackend();
        Assert.Throws<NotSupportedException>(() => AudioExporter.Export(plan, path, AudioFileFormat.Flac, backend));
        Assert.Equal("original", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(directory.Path));
    }

    [Fact]
    [Trait("Category", "NativeCodec")]
    public async Task FlacPreservesFormatAndChecksKnownLengthsAtNativeRate()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "stereo.flac");
        var format = new PcmFormat(48000, 2);
        using var backend = new SoundFlowBackend();
        using (var encoder = backend.OpenEncoder(path, format, AudioFileFormat.Flac))
        {
            var samples = new float[8192];
            Array.Fill(samples, 0.25f);
            for (var i = 0; i < 12; i++) encoder.Write(samples);
        }
        using var library = new AudioLibrary(backend, new AudioStorage(directory.Path, 0));
        using (var converted = await library.DecodeAsync(path, new(24000, 1)))
            Assert.InRange(converted.FrameCount, 24574, 24578);
        using (var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
        {
            Assert.Equal(49152, FlacStreamInfo.ExpectedFrames(file, 48000));
            foreach (var count in new[] { 1L << 31, 1L << 32, (1L << 36) - 1, 0L })
            {
                FlacStreamInfo.Complete(file, count);
                Assert.Equal(count, FlacStreamInfo.ExpectedFrames(file, 48000));
            }
        }
        using (var unknown = await library.DecodeAsync(path, format))
        {
            Assert.Equal(49152, unknown.FrameCount);
            Assert.Equal(0.25f, unknown.Sample(49151, 1));
        }
        using (var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
        {
            FlacStreamInfo.Complete(file, 49152);
            file.SetLength(file.Length - 100);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => library.DecodeAsync(path, format));
        Assert.Single(Directory.GetFiles(directory.Path));
    }

    private sealed class FailingStream : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("Disk full");
        public override int Read(Span<byte> buffer) => throw new IOException("Device removed");
    }

    [Fact]
    public void NativeCallbackFailuresRemainVisibleAfterCodecSwallowsException()
    {
        using var stream = new FailingStream();
        using var input = new CodecFile(stream);
        using var output = new CodecFile(stream);
        Assert.Throws<IOException>(() => input.Read(new byte[1], 0, 1));
        Assert.Contains("Device removed", Assert.Throws<IOException>(input.Check).Message);
        Assert.Throws<IOException>(() => output.Write(new byte[1]));
        Assert.Contains("Disk full", Assert.Throws<IOException>(output.Check).Message);
    }
}
