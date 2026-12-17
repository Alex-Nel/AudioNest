using AudioNest.Hardware;
using System.Buffers.Binary;

namespace AudioNest.Audio;

/// <summary>Streaming PCM16 WAV writer. Uses the same render path as playback.</summary>
public static class WaveExporter
{
    /// <summary>Stream a render plan as PCM16 WAV, replacing the destination only on success.</summary>
    public static void Export(RenderPlan plan, string path, CancellationToken cancellationToken = default,
        IProgress<double>? progress = null)
    {
        var header = WaveHeader.Pcm16(plan.Format, plan.Duration);

        AudioExporter.WriteAtomically(plan, path, cancellationToken, temp =>
        {
            AudioDiskSpace.Require(Path.GetDirectoryName(Path.GetFullPath(temp))!, header.FileBytes, "WAV export");
            using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write);
            header.Write(stream);
            var pcm = new byte[AudioExporter.BlockFrames * plan.Format.Channels * sizeof(short)];
            AudioExporter.RenderBlocks(plan, cancellationToken, block =>
            {
                for (var i = 0; i < block.Length; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)Math.Round(block[i] * short.MaxValue));
                stream.Write(pcm.AsSpan(0, block.Length * 2));
            }, progress);
            if (stream.Position != header.FileBytes) throw new IOException("Incomplete WAV export.");
            stream.Flush(true);
        });
    }
}
