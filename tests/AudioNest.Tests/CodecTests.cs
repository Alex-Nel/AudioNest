using AudioNest.Audio;
using AudioNest.Application;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Hardware.SoundFlow;
using Xunit;

namespace AudioNest.Tests;

public sealed class CodecTests
{
    [Fact]
    [Trait("Category", "NativeCodec")]
    public void DecoderSessionReadsWholeFramesAndReleasesFileAfterCancellation()
    {
        using var directory = new TempDirectory();
        var path = TestProjects.WriteWave(directory.Path, 4099);
        using var backend = new SoundFlowBackend();
        var expected = backend.Decode(path, new(48000, 2));
        using (var decoder = backend.OpenDecoder(path, expected.Format))
        {
            Assert.Equal(expected.Format, decoder.Format);
            var block = new float[254];
            var offset = 0;
            while (decoder.Read(block) is var frames && frames > 0)
            {
                var count = frames * decoder.Format.Channels;
                Assert.True(expected.Samples.AsSpan(offset, count).SequenceEqual(block.AsSpan(0, count)));
                offset += count;
            }
            Assert.Equal(expected.Samples.Length, offset);
            Assert.Throws<OperationCanceledException>(() => decoder.Read(block, new CancellationToken(true)));
        }
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Theory]
    [Trait("Category", "NativeCodec")]
    [InlineData(AudioFileFormat.Wav)]
    [InlineData(AudioFileFormat.Mp3)]
    [InlineData(AudioFileFormat.Aac)]
    [InlineData(AudioFileFormat.Ogg)]
    [InlineData(AudioFileFormat.Flac)]
    public async Task NativeFormatsExportAndImportWithNonSilentAudio(AudioFileFormat format)
    {
        using var directory = new TempDirectory();
        using var backend = new SoundFlowBackend();
        var samples = Enumerable.Range(0, 48000 * 2).Select(i => 0.3f * MathF.Sin(i / 2 * 2 * MathF.PI * 440 / 48000)).ToArray();
        var buffer = new AudioBuffer(new DecodedAudio(new PcmFormat(48000, 2), samples));
        var path = Path.Combine(directory.Path, "roundtrip." + AudioFileType.For(format).Extension);
        AudioExporter.Export(new RenderPlan(TestProjects.Create(48000), _ => buffer), path, format, backend);
        Assert.True(new FileInfo(path).Length > 100);
        var decoded = backend.Decode(path, new PcmFormat(48000, 2));
        Assert.InRange(decoded.FrameCount, 46000, 53000);
        Assert.Contains(decoded.Samples, sample => Math.Abs(sample) > 0.1);
        using var library = new AudioLibrary(backend, new(directory.Path, 0));
        using var disk = await library.DecodeAsync(path, decoded.Format);
        Assert.True(disk.IsDiskBacked);
        Assert.Equal(decoded.FrameCount, disk.FrameCount);
        var actual = new float[decoded.Samples.Length];
        disk.Source.Offline.Read(0, actual);
        Assert.True(decoded.Samples.AsSpan().SequenceEqual(actual));
    }

    [Theory]
    [Trait("Category", "NativeCodec")]
    [InlineData(AudioFileFormat.Wav)]
    [InlineData(AudioFileFormat.Mp3)]
    [InlineData(AudioFileFormat.Aac)]
    [InlineData(AudioFileFormat.Ogg)]
    [InlineData(AudioFileFormat.Flac)]
    public void NativeFormatsExportOnlyTrimmedClipWithClipAndTrackEffects(AudioFileFormat format)
    {
        using var directory = new TempDirectory();
        using var backend = new SoundFlowBackend();
        var project = TestProjects.Create(96000, 480000);
        var clip = project.Tracks[0].Clips[0] with
        {
            SourceOffset = 48000,
            Length = 48000,
            Volume = 0.5f,
            Effects = [new(EffectKind.Gain, 2)]
        };
        project = project with
        {
            Tracks = [project.Tracks[0] with
        {
            Clips = [clip, clip with { Id = Guid.NewGuid() }],
            Volume = 0.5f, Effects = [new(EffectKind.Gain, 0.5f)]
        }]
        };
        var samples = Enumerable.Range(0, 96000 * 2)
            .Select(i => i < 96000 ? 0f : 0.4f * MathF.Sin(i / 2 * 2 * MathF.PI * 440 / 48000)).ToArray();
        var buffer = new AudioBuffer(new DecodedAudio(new(48000, 2), samples));
        var path = Path.Combine(directory.Path, "clip." + AudioFileType.For(format).Extension);
        AudioExporter.Export(new RenderPlan(ClipExport.Create(project, clip.Id), _ => buffer), path, format, backend);
        var decoded = backend.Decode(path, new(48000, 2));
        Assert.InRange(decoded.FrameCount, 46000, 53000);
        var peak = decoded.Samples.Max(s => Math.Abs(s));
        Assert.InRange(peak, 0.08f, 0.13f);
    }
}
