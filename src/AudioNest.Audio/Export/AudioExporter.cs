using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>Offline block rendering with atomic destination replacement after encoder finalization.</summary>
public static class AudioExporter
{
    /// <summary>Render a mixdown to a temporary file and publish it only after encoding succeeds.</summary>
    public static void Export(RenderPlan plan, string path, AudioFileFormat format, IAudioEncoderFactory backend,
        CancellationToken cancellationToken = default, IProgress<double>? progress = null)
    {
        // The WAV writer owns its RIFF header and PCM16 conversion; other formats use the backend.
        if (format == AudioFileFormat.Wav)
        {
            WaveExporter.Export(plan, path, cancellationToken, progress);
            return;
        }

        WriteAtomically(path, cancellationToken, temp =>
        {
            using var encoder = backend.OpenEncoder(temp, plan.Format, format);
            RenderBlocks(plan, cancellationToken, encoder.Write, progress);
        });
    }

    internal static void RenderBlocks(RenderPlan plan, CancellationToken cancellationToken, Action<Span<float>> write,
        IProgress<double>? progress)
    {
        const int blockFrames = 4096;
        var channels = plan.Format.Channels;
        var buffer = new float[blockFrames * channels];
        for (long frame = 0; frame < plan.Duration;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frames = (int)Math.Min(blockFrames, plan.Duration - frame);
            var block = buffer.AsSpan(0, frames * channels);
            plan.Render(frame, block, cancellationToken);
            write(block);
            frame += frames;
            progress?.Report((double)frame / plan.Duration);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    // Publish only after the writer has flushed and disposed its encoder or stream.
    internal static void WriteAtomically(string path, CancellationToken cancellationToken, Action<string> write)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            write(temp);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
