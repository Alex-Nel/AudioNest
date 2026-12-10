using AudioNest.Application;
using AudioNest.Audio;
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
        if (!CanEdit || (redo ? _session.RedoProject : _session.UndoProject) is not { } project) return;
        try
        {
            _transport.Pause();
            _pendingEditPlan = PreparePlan(project);
            if (redo) _session.Redo();
            else _session.Undo();
        }
        catch (Exception ex) { ReportError(ex); }
        finally { _pendingEditPlan = null; }
    }

    /// <summary>Decode and prepare all assets at a new rate before publishing the edit.</summary>
    public async Task ChangeSampleRateAsync(int rate)
    {
        if (!CanEdit || rate == Project.SampleRate) return;
        await RunAsync(async () =>
        {
            ProjectSampleRate.Validate(rate);
            _transport.Pause();
            _outputPeak = 0;

            var format = new PcmFormat(rate, 2);
            var staged = new Dictionary<Guid, AudioBuffer>();

            // Reuse already decoded variants where possible, otherwise decode off the UI thread.
            foreach (var asset in Project.Assets)
            {
                var buffer = _library.TryGet(asset.Id, format, out var cached) ? cached! :
                    await Task.Run(() => new AudioBuffer(_backend.Decode(asset.Path, format)));
                if (buffer.Format != format) throw new InvalidDataException("Decoded audio does not match the requested sample rate.");
                staged.Add(asset.Id, buffer);
            }

            var next = ProjectSampleRate.Change(Project, rate, staged.ToDictionary(p => p.Key, p => p.Value.FrameCount));

            // Stage decoding, validation, and normalization before publishing either
            // metadata or cache variants. Failure leaves the old session playable.
            RefreshPluginAvailability();
            var plan = _pluginAudio.Prepare(next, id => staged[id]);
            foreach (var (id, buffer) in staged) _library.Add(id, buffer);
            _pendingEditPlan = _preparedPlan = plan;
            try { _session.Apply("Change project sample rate", _ => next); }
            finally { _pendingEditPlan = null; }
            _status = $"Project sample rate changed to {rate:N0} Hz. Playback is paused.";
        });
    }

    /// <summary>Copy source media into project-owned storage, then import it as a clip.</summary>
    public async Task ImportAsync(string path)
    {
        if (!CanEdit) return;
        await RunAsync(async () =>
        {
            _transport.Pause();
            if (SelectedTrackId is null) _session.Apply("Add track", ProjectEdits.AddTrack);
            Directory.CreateDirectory(_workspace);
            var owned = Path.Combine(_workspace, $"{Guid.NewGuid():N}{Path.GetExtension(path)}");
            await Task.Run(() => File.Copy(path, owned));
            await ImportCoreAsync(owned, SelectedTrackId!.Value, Position, Path.GetFileNameWithoutExtension(path));
            _status = "Audio imported. Your source file is unchanged.";
        });
    }

    /// <summary>Decode a project-owned file and add a matching asset and timeline clip.</summary>
    private async Task ImportCoreAsync(string path, Guid track, long at, string? name = null)
    {
        var id = Guid.NewGuid();
        var format = Format;
        var buffer = await Task.Run(() => new AudioBuffer(_backend.Decode(path, format)));
        _library.Add(id, buffer);
        _session.Apply("Import audio", p => ProjectEdits.Import(p,
            new AudioAsset(id, path, buffer.FrameCount), name ?? Path.GetFileNameWithoutExtension(path), track, at));
    }

    /// <summary>Reset playback, inspector, and media cache to a blank project.</summary>
    public void New()
    {
        if (!CanEdit) return;
        _transport.Stop();
        Inspector.Reset();
        _projectPath = null;
        _session.Open(ProjectEdits.AddTrack(new AudioProject()));
        _library.Clear();
        _status = "New project.";
        Notify();
    }

    /// <summary>Stage project load, decoding, and preparation before replacing the session.</summary>
    public async Task OpenAsync(string path)
    {
        if (!CanEdit) return;
        await RunAsync(async () =>
        {
            _transport.Pause();
            var project = await _store.LoadAsync(path);

            // Stage all decoding first. A failed open leaves the current project playable.
            var staged = new List<(AudioAsset Asset, AudioBuffer Buffer)>();
            foreach (var asset in project.Assets)
            {
                var buffer = await Task.Run(() => new AudioBuffer(_backend.Decode(asset.Path, new PcmFormat(project.SampleRate, 2))));
                if (buffer.FrameCount != asset.FrameCount) throw new InvalidDataException("Project media length has changed.");
                staged.Add((asset, buffer));
            }

            RefreshPluginAvailability();
            var prepared = _pluginAudio.Prepare(project, id => staged.First(s => s.Asset.Id == id).Buffer);

            _transport.Stop();
            Inspector.Reset();
            _library.Clear();

            foreach (var item in staged) _library.Add(item.Asset.Id, item.Buffer);
            _projectPath = path;
            _pendingEditPlan = _preparedPlan = prepared;
            try { _session.Open(project); }
            finally { _pendingEditPlan = null; }
            _status = "Project opened.";
        });
    }

    /// <summary>Persist the current project and mark its snapshot as saved.</summary>
    public async Task SaveAsync(string? path = null)
    {
        if (!CanEdit) return;
        path ??= _projectPath;
        if (path is null) return;
        await RunAsync(async () =>
        {
            await _store.SaveAsync(Project, path);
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
        await RunAsync(async () =>
        {
            // Export owns a separate graph; it must not advance playback's processor state.
            RefreshPluginAvailability();
            var plan = _pluginAudio.Prepare(project, id => _library[id, new PcmFormat(project.SampleRate, 2)], _preparedPlan);
            await Task.Run(() => AudioExporter.Export(plan, path, fileFormat, _backend));
            _status = $"{AudioFileType.For(fileFormat).Name} exported.";
        });
    }
}
