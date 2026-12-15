using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>Offline block rendering with atomic destination replacement after encoder finalization.</summary>
public static class AudioExporter
{
    /// <summary>Render a mixdown to a temporary file and publish it only after encoding succeeds.</summary>
    public static void Export(RenderPlan plan, string path, AudioFileFormat format, IAudioBackend backend,
        CancellationToken cancellationToken = default)
    {
        // The WAV writer owns its RIFF header and PCM16 conversion; other formats use the backend.
        if (format == AudioFileFormat.Wav)
        {
            WaveExporter.Export(plan, path, cancellationToken);
            return;
        }

        WriteAtomically(path, temp =>
        {
            using var encoder = backend.OpenEncoder(temp, plan.Format, format);
            RenderBlocks(plan, cancellationToken, encoder.Write);
        });
    }

    internal static void RenderBlocks(RenderPlan plan, CancellationToken cancellationToken, Action<Span<float>> write)
    {
        const int blockFrames = 4096;
        var channels = plan.Format.Channels;
        var buffer = new float[blockFrames * channels];
        for (long frame = 0; frame < plan.Duration;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frames = (int)Math.Min(blockFrames, plan.Duration - frame);
            var block = buffer.AsSpan(0, frames * channels);
            plan.Render(frame, block);
            write(block);
            frame += frames;
        }
    }

    // Publish only after the writer has flushed and disposed its encoder or stream.
    internal static void WriteAtomically(string path, Action<string> write)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            write(temp);
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
