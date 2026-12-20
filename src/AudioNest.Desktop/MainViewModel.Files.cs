using AudioNest.Application;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Desktop;

// File/history paths stage fallible work before replacing the active metadata and audio.
public sealed partial class MainViewModel
{
    public void Undo() => RestoreHistory(false);

    public void Redo() => RestoreHistory(true);

    /// <summary>Prepare the target history snapshot before committing undo or redo.</summary>
    private void RestoreHistory(bool redo)
    {
        if (!CanEdit) return;
        try
        {
            _preview?.Cancel();
            var target = redo ? _session.RedoProject : _session.UndoProject;
            if (target is not null && _audioSession.NeedsWorker(target))
                _ = RunAsync(redo ? "Preparing audio for redo" : "Preparing audio for undo", async token =>
                {
                    await _audioSession.RestoreHistoryAsync(redo, token);
                    _status = redo ? "Redo" : "Undo";
                }, pending: target);
            else _audioSession.RestoreHistory(redo);
        }
        catch (Exception ex) { ReportError(ex); }
    }

    /// <summary>Decode and prepare all assets at a new rate before publishing the edit.</summary>
    public async Task ChangeSampleRateAsync(int rate)
    {
        if (!CanEdit || rate == Project.SampleRate) return;
        await RunAsync($"Converting audio to {rate:N0} Hz", async token =>
        {
            _outputPeak = 0;
            _progress = new($"Converting audio to {rate:N0} Hz");
            await _audioSession.ChangeSampleRateAsync(rate, token, _progress);
            _status = $"Project sample rate changed to {rate:N0} Hz. Playback is paused.";
        });
    }

    /// <summary>Import a new clip, sharing an existing original when the bytes match.</summary>
    public Task ImportAsync(string path) => ImportFilesAsync([path]);

    public async Task ImportFilesAsync(IReadOnlyList<string> paths)
    {
        if (!CanEdit || paths.Count == 0) return;
        await RunAsync("Importing audio", async token =>
        {
            _progress = new("Importing audio");
            await _audioSession.ImportFilesAsync(_workspace, paths, SelectedTrackId, token, _progress, _progress);
            _status = paths.Count == 1 ? "Audio imported. Your source file is unchanged." :
                $"{paths.Count} clips imported. Your source files are unchanged.";
        });
    }

    /// <summary>Reset playback, inspector, and media cache to a blank project.</summary>
    public void New()
    {
        if (!CanEdit) return;
        try
        {
            _preview?.Cancel();
            _audioSession.New();
            Inspector.Reset();
            _projectPath = null;
            _status = "New project.";
            Notify();
        }
        catch (Exception ex) { ReportError(ex); }
    }

    /// <summary>Stage project load, decoding, and preparation before replacing the session.</summary>
    public async Task OpenAsync(string path)
    {
        if (!CanEdit) return;
        await RunAsync("Opening project", async token =>
        {
            _progress = new("Loading media");
            await _audioSession.OpenFileAsync(_store, path, token, _progress);
            Inspector.Reset();
            _projectPath = path;
            _status = "Project opened.";
        });
    }

    /// <summary>Persist the current project and mark its snapshot as saved.</summary>
    public async Task SaveAsync(string? path = null)
    {
        if (!CanEdit) return;
        path ??= _projectPath;
        if (path is null) return;
        await RunAsync("Saving project and media", async token =>
        {
            await _audioSession.SaveAsync(_store, path, _clipboard, token);
            _projectPath = path;
            _status = "Project and media saved.";
        }, allowPlaybackStop: true);
    }

    /// <summary>Render an independent offline graph so exporting does not change playback state.</summary>
    public Task ExportAsync(string path, AudioFileFormat fileFormat = AudioFileFormat.Wav)
        => ExportProjectAsync(Project, path, fileFormat, "Exporting project");

    public bool CanExportClip(Guid clipId) => CanEdit && _timeline.Clip(clipId) is not null;

    /// <summary>Request export options for the captured clip, not the current selection/group.</summary>
    public void RequestClipExport(Guid clipId)
    {
        if (CanExportClip(clipId)) ClipExportRequested?.Invoke(clipId);
    }

    /// <summary>Export one source-bounded clip through its own and its parent track's processing.</summary>
    public async Task ExportClipAsync(Guid clipId, string path, AudioFileFormat fileFormat = AudioFileFormat.Wav)
    {
        if (!CanExportClip(clipId)) return;
        await ExportProjectAsync(ClipExport.Create(Project, clipId), path, fileFormat, "Exporting clip");
    }

    internal Task CheckExportAsync(string path) => _audioSession.CheckExportAsync(path, _clipboard);

    private async Task ExportProjectAsync(AudioProject project, string path, AudioFileFormat fileFormat, string operation)
    {
        if (!CanEdit) return;
        await RunAsync(operation, async token =>
        {
            _progress = new(operation);
            path = Path.GetFullPath(path);
            await _audioSession.CheckExportAsync(path, _clipboard, token);
            await _engine.Export.ExportAsync(project, path, fileFormat, token, _progress);
            _status = $"{AudioFileType.For(fileFormat).Name} exported.";
        }, allowPlaybackStop: true);
    }
}
