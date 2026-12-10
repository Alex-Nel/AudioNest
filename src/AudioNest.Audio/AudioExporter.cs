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

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var encoder = backend.OpenEncoder(temp, plan.Format, format))
            {
                var buffer = new float[4096 * plan.Format.Channels];
                for (long frame = 0; frame < plan.Duration; frame += 4096)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // The final block may contain fewer than 4096 frames.
                    var block = buffer.AsSpan(0, (int)Math.Min(4096, plan.Duration - frame) * plan.Format.Channels);
                    plan.Render(frame, block);
                    encoder.Write(block);
                }
            }

            // Disposing the encoder flushes delayed frames before the temporary file is published.
            File.Move(temp, path, true);
        }
        
        // Keep cancelled or failed exports from leaving an incomplete destination.
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
