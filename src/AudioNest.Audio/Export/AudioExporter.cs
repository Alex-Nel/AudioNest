using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>Offline block rendering with atomic destination replacement after encoder finalization.</summary>
public static class AudioExporter
{
    internal const int BlockFrames = 4096;
    /// <summary>Render a mixdown to a temporary file and publish it only after encoding succeeds.</summary>
    public static void Export(RenderPlan plan, string path, AudioFileFormat format, IAudioEncoderFactory backend,
        CancellationToken cancellationToken = default, IProgress<double>? progress = null)
    {
        // The WAV writer owns container selection and PCM16 conversion.
        if (format == AudioFileFormat.Wav)
        {
            WaveExporter.Export(plan, path, cancellationToken, progress);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (format == AudioFileFormat.Flac) FlacLimits.RequireFrameCount(plan.Duration);
        WriteAtomically(plan, path, cancellationToken, temp =>
        {
            using var encoder = backend.OpenEncoder(temp, plan.Format, format);
            RenderBlocks(plan, cancellationToken, encoder.Write, progress);
        });
    }

    internal static void RenderBlocks(RenderPlan plan, CancellationToken cancellationToken, Action<Span<float>> write,
        IProgress<double>? progress)
    {
        var channels = plan.Format.Channels;
        using var buffer = new OfflineScratch(BlockFrames * channels);
        var mixer = plan.CreateExportMixer();
        for (long frame = 0; frame < plan.Duration;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frames = (int)Math.Min(BlockFrames, plan.Duration - frame);
            var block = buffer.Samples[..(frames * channels)];
            if (mixer is null) plan.Render(frame, block, cancellationToken);
            else plan.RenderExport(mixer, frame, block, cancellationToken);
            write(block);
            frame += frames;
            progress?.Report((double)frame / plan.Duration);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    // Publish only after the writer has flushed and disposed its encoder or stream.
    internal static void WriteAtomically(RenderPlan plan, string path, CancellationToken cancellationToken, Action<string> write)
    {
        cancellationToken.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        var replace = File.Exists(path);
        if (replace) ExportDestination.Check(path, plan.Assets.Select(asset => asset.Path), cancellationToken);

        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            write(temp);
            cancellationToken.ThrowIfCancellationRequested();
            // A file created while this render was running was never approved for replacement.
            File.Move(temp, path, overwrite: replace);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
