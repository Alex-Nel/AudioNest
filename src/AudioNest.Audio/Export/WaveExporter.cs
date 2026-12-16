using System.Text;

namespace AudioNest.Audio;

/// <summary>Streaming PCM16 RIFF writer. Uses the same render path as playback.</summary>
public static class WaveExporter
{
    /// <summary>Stream a render plan as PCM16 WAV, replacing the destination only on success.</summary>
    public static void Export(RenderPlan plan, string path, CancellationToken cancellationToken = default,
        IProgress<double>? progress = null)
    {
        // Classic RIFF uses 32-bit chunk lengths, so reject oversized mixes before creating a file.
        var dataBytes = checked(plan.Duration * plan.Format.Channels * sizeof(short));
        if (dataBytes > uint.MaxValue - 36) throw new NotSupportedException("Mixdown exceeds WAV's 4 GB limit.");

        AudioExporter.WriteAtomically(path, cancellationToken, temp =>
        {
            Hardware.AudioDiskSpace.Require(Path.GetDirectoryName(Path.GetFullPath(temp))!, dataBytes + 44, "WAV export");
            using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write);
            using var writer = new BinaryWriter(stream, Encoding.ASCII);

            // RIFF stores byte counts, while RenderPlan addresses interleaved float frames.
            writer.Write("RIFF"u8);
            writer.Write((uint)(36 + dataBytes));
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)plan.Format.Channels);
            writer.Write(plan.Format.SampleRate);
            writer.Write(plan.Format.SampleRate * plan.Format.Channels * 2);
            writer.Write((short)(plan.Format.Channels * 2));
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write((uint)dataBytes);

            AudioExporter.RenderBlocks(plan, cancellationToken, block =>
            {
                foreach (var sample in block)
                    writer.Write((short)Math.Round(sample * short.MaxValue));
            }, progress);
            stream.Flush(true);
        });
    }
}
