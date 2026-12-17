using AudioNest.Audio;
using AudioNest.Hardware;
using AudioNest.Hardware.SoundFlow;
using Xunit;

namespace AudioNest.Tests;

public sealed class LargeWaveTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void FirstOverflowingFramePromotesWithoutLosingCounts(int channels, bool capture)
    {
        var format = new PcmFormat(192000, channels);
        var stride = channels * (capture ? 4 : 2);
        var classic = capture ? 92 : 44;
        var last = (uint.MaxValue - (classic - 8)) / stride;
        byte[] Header(long frames)
        {
            using var stream = new MemoryStream();
            var header = capture ? WaveHeader.Float32(format, frames) : WaveHeader.Pcm16(format, frames);
            header.Write(stream);
            Assert.Equal(header.FileBytes, stream.Length + frames * stride);
            return stream.ToArray();
        }
        var small = Header(last);
        Assert.Equal(classic, small.Length);
        Assert.True(small.AsSpan(0, 4).SequenceEqual("RIFF"u8));
        Assert.Equal(last * stride + classic - 8, BitConverter.ToUInt32(small, 4));
        foreach (var frames in new[] { last + 1, uint.MaxValue + 17L })
        {
            var large = Header(frames);
            Assert.Equal(capture ? 92 : 80, large.Length);
            Assert.True(large.AsSpan(0, 4).SequenceEqual("RF64"u8));
            Assert.True(large.AsSpan(12, 4).SequenceEqual("ds64"u8));
            Assert.Equal(uint.MaxValue, BitConverter.ToUInt32(large, 4));
            Assert.Equal(uint.MaxValue, BitConverter.ToUInt32(large, large.Length - 4));
            Assert.Equal(frames * stride + large.Length - 8, BitConverter.ToInt64(large, 20));
            Assert.Equal(frames * stride, BitConverter.ToInt64(large, 28));
            Assert.Equal(frames, BitConverter.ToInt64(large, 36));
        }
    }

    [Theory]
    [InlineData("RF64", false)]
    [InlineData("BW64", true)]
    public async Task ExtendedWavImportsAsOneDiskSourceAndRejectsTruncation(string id, bool extensible)
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "take.wav");
        using (var writer = new BinaryWriter(File.Create(path)))
        {
            writer.Write(System.Text.Encoding.ASCII.GetBytes(id));
            writer.Write(uint.MaxValue);
            writer.Write("WAVEds64"u8);
            writer.Write(28);
            writer.Write(0L);
            writer.Write(12L);
            writer.Write(2L);
            writer.Write(0);
            writer.Write("JUNK"u8);
            writer.Write(1);
            writer.Write((short)0);
            writer.Write("fmt "u8);
            writer.Write(extensible ? 40 : 16);
            writer.Write((ushort)(extensible ? 0xfffe : 1));
            writer.Write((ushort)2);
            writer.Write(48000);
            writer.Write(48000 * 6);
            writer.Write((ushort)6);
            writer.Write((ushort)24);
            if (extensible)
            {
                writer.Write((ushort)22);
                writer.Write((ushort)24);
                writer.Write(3);
                writer.Write(new Guid("00000001-0000-0010-8000-00aa00389b71").ToByteArray());
            }
            writer.Write("data"u8);
            writer.Write(uint.MaxValue);
            writer.Write(new byte[] { 0, 0, 128, 0, 0, 64, 0, 0, 32, 0, 0, 192 });
            writer.BaseStream.Position = 20;
            writer.Write(writer.BaseStream.Length - 8);
        }
        using var backend = new SoundFlowBackend();
        using var library = new AudioLibrary(backend, new AudioStorage(temp.Path, 0));
        var format = new PcmFormat(48000, 2);
        using var audio = await library.DecodeAsync(path, format);
        Assert.Equal(2, audio.FrameCount);
        Assert.Equal(-1f, audio.Sample(0, 0));
        Assert.Equal(0.5f, audio.Sample(0, 1));
        Assert.Equal(0.25f, audio.Sample(1, 0));
        Assert.Equal(-0.5f, audio.Sample(1, 1));
        using (var file = File.OpenWrite(path)) file.SetLength(file.Length - 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => library.DecodeAsync(path, format));
    }

    [Fact]
    public void LegacyInterruptedTakeRetainsItsOriginalPayloadOffset()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, $"Take-20260901-133000-{Guid.NewGuid():N}.wav");
        var format = new PcmFormat(48000, 1);
        using (var file = File.Create(path))
        {
            WaveHeader.Float32(format, 0, legacy: true).Write(file);
            file.Write(BitConverter.GetBytes(-0.375f));
            file.WriteByte(1);
        }
        File.WriteAllText(path + ".pending", "AudioNestTake1");
        Assert.Equal(path, Assert.Single(TakeRecovery.Recover(temp.Path)));
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(60, bytes.Length);
        Assert.Equal(4, BitConverter.ToInt32(bytes, 52));
        Assert.Equal(-0.375f, BitConverter.ToSingle(bytes, 56));
    }
}
