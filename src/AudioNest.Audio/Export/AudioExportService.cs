using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Audio;

public interface IAudioExportService
{
    Task ExportAsync(AudioProject project, string path, AudioFileFormat format,
        CancellationToken cancellationToken = default, IProgress<double>? progress = null);
}

internal sealed class AudioExportService(IAudioEncoderFactory encoders, Func<AudioProject, CancellationToken, Task<RenderPlan>> prepare,
    AudioDiagnostics diagnostics)
    : IAudioExportService
{
    public async Task ExportAsync(AudioProject project, string path, AudioFileFormat format,
        CancellationToken cancellationToken = default, IProgress<double>? progress = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Resolve shared media on the control thread, then render an independent graph on a worker.
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        using var plan = await prepare(project, cancellationToken);
        await Task.Run(() =>
        {
            var renderStart = System.Diagnostics.Stopwatch.GetTimestamp();
            AudioExporter.Export(plan, path, format, encoders, cancellationToken, progress);
            // End at publication, independent of when the UI resumes.
            diagnostics.Exported(start, renderStart, plan);
        }, cancellationToken);
    }
}
