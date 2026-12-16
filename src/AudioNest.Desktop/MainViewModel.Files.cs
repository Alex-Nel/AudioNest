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
                _ = RunAsync(async token =>
                {
                    await _audioSession.RestoreHistoryAsync(redo, token);
                    _status = redo ? "Redo" : "Undo";
                });
            else _audioSession.RestoreHistory(redo);
        }
        catch (Exception ex) { ReportError(ex); }
    }

    /// <summary>Decode and prepare all assets at a new rate before publishing the edit.</summary>
    public async Task ChangeSampleRateAsync(int rate)
    {
        if (!CanEdit || rate == Project.SampleRate) return;
        await RunAsync(async token =>
        {
            _outputPeak = 0;
            _progress = new("Converting media");
            await _audioSession.ChangeSampleRateAsync(rate, token, _progress);
            _status = $"Project sample rate changed to {rate:N0} Hz. Playback is paused.";
        });
    }

    /// <summary>Copy source media into project-owned storage, then import it as a clip.</summary>
    public async Task ImportAsync(string path)
    {
        if (!CanEdit) return;
        await RunAsync(async token =>
        {
            _engine.Transport.Pause();
            Directory.CreateDirectory(_workspace);
            var owned = Path.Combine(_workspace, $"{Guid.NewGuid():N}{Path.GetExtension(path)}");
            try
            {
                await using (var input = File.OpenRead(path))
                {
                    AudioDiskSpace.Require(_workspace, input.Length, "imported media");
                    await using var output = new FileStream(owned, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                    await input.CopyToAsync(output, token);
                }
                _progress = new("Importing");
                await _audioSession.ImportAsync(owned, SelectedTrackId, Position, Path.GetFileNameWithoutExtension(path), token, _progress);
            }
            catch
            {
                if (!Project.Assets.Any(a => a.Path == owned)) File.Delete(owned);
                throw;
            }
            _status = "Audio imported. Your source file is unchanged.";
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
        await RunAsync(async token =>
        {
            _engine.Transport.Pause();
            var project = await _store.LoadAsync(path, token);
            _progress = new("Loading media");
            await _audioSession.OpenAsync(project, () =>
            {
                Inspector.Reset();
                _projectPath = path;
            }, token, _progress);
            _status = "Project opened.";
        });
    }

    /// <summary>Persist the current project and mark its snapshot as saved.</summary>
    public async Task SaveAsync(string? path = null)
    {
        if (!CanEdit) return;
        path ??= _projectPath;
        if (path is null) return;
        await RunAsync(async token =>
        {
            await _store.SaveAsync(Project, path, token);
            _projectPath = path;
            _session.MarkSaved();
            _status = "Project and media saved.";
        });
    }

    /// <summary>Render an independent offline graph so exporting does not change playback state.</summary>
    public async Task ExportAsync(string path, AudioFileFormat fileFormat = AudioFileFormat.Wav)
        => await ExportProjectAsync(Project, path, fileFormat);

    public bool CanExportClip(Guid clipId) => CanEdit && Project.Tracks.Any(t => t.Clips.Any(c => c.Id == clipId));

    /// <summary>Request export options for the captured clip, not the current selection/group.</summary>
    public void RequestClipExport(Guid clipId)
    {
        if (CanExportClip(clipId)) ClipExportRequested?.Invoke(clipId);
    }

    /// <summary>Export one source-bounded clip through its own and its parent track's processing.</summary>
    public async Task ExportClipAsync(Guid clipId, string path, AudioFileFormat fileFormat = AudioFileFormat.Wav)
    {
        if (!CanExportClip(clipId)) return;
        await ExportProjectAsync(ClipExport.Create(Project, clipId), path, fileFormat);
    }

    private async Task ExportProjectAsync(AudioProject project, string path, AudioFileFormat fileFormat)
    {
        if (!CanEdit) return;
        await RunAsync(async token =>
        {
            _progress = new("Exporting");
            await _engine.Export.ExportAsync(project, path, fileFormat, token, _progress);
            _status = $"{AudioFileType.For(fileFormat).Name} exported.";
        });
    }
}
