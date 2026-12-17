using AudioNest.Audio;
using AudioNest.Hardware;
using AudioNest.Hardware.SoundFlow;
using Xunit;

namespace AudioNest.Tests;

public sealed class LongCodecTests
{
    // Run the same native round trip at CI size or on a dedicated stress volume.
    [Theory]
    [Trait("Category", "NativeCodec")]
    [InlineData(AudioFileFormat.Flac)]
    [InlineData(AudioFileFormat.Ogg)]
    [InlineData(AudioFileFormat.Mp3)]
    [InlineData(AudioFileFormat.Aac)]
    public async Task NativeTailSurvivesDiskImportAndRandomAccess(AudioFileFormat type)
    {
        var root = Environment.GetEnvironmentVariable("AUDIONEST_LONG_CODEC_DIR");
        var large = !string.IsNullOrWhiteSpace(root);
        var directory = Directory.CreateDirectory(Path.Combine(large ? root! : Path.GetTempPath(),
            $"AudioNest-codec-{Guid.NewGuid():N}")).FullName;
        try
        {
            var path = Path.Combine(directory, "signal." + AudioFileType.For(type).Extension);
            var format = new PcmFormat(48000, 1);
            var lossless = type is AudioFileFormat.Flac or AudioFileFormat.Ogg;
            var frames = (large ? 1L << 31 : 65536L) + 12345;
            if (large) AudioDiskSpace.Require(directory, 13L << 30, "large codec test");
            using var backend = new SoundFlowBackend();
            var block = new float[4096];
            var random = new Random(23);
            if (lossless)
                for (var i = 0; i < block.Length; i++) block[i] = random.NextSingle() * 1.8f - 0.9f;
            using (var encoder = backend.OpenEncoder(path, format, type))
            {
                for (long at = 0; at < frames; at += block.Length)
                {
                    if (frames - at <= 12345)
                        for (var i = 0; i < block.Length; i++)
                            block[i] = lossless ? 0.3125f : 0.5f * MathF.Sin(i * MathF.PI / 32);
                    encoder.Write(block.AsSpan(0, (int)Math.Min(block.Length, frames - at)));
                }
            }
            if (large && lossless) Assert.True(new FileInfo(path).Length > uint.MaxValue);
            if (type == AudioFileFormat.Flac)
            {
                using var file = File.OpenRead(path);
                Assert.Equal(frames, FlacStreamInfo.ExpectedFrames(file, format.SampleRate));
            }
            using var library = new AudioLibrary(backend, new AudioStorage(directory, 0));
            using var audio = await library.DecodeAsync(path, format);
            Assert.True(audio.IsDiskBacked);
            Assert.Equal(0, library.Storage.ResidentBytes);
            Assert.InRange(audio.FrameCount, frames, frames + (lossless ? 0 : 3072));
            var tail = new float[8192];
            audio.Source.Offline.Read(audio.FrameCount - tail.Length, tail);
            if (lossless)
            {
                Assert.Equal(0.3125f, audio.Sample(frames - 1, 0));
                Assert.Equal(0.3125f, audio.Sample(frames - 12345, 0));
            }
            else Assert.True(tail.Max() > 0.25f);
            Assert.True(float.IsFinite(audio.Sample(0, 0)));
        }
        finally { Directory.Delete(directory, true); }
    }
}
