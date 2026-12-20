using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Application;

// File operations participate in the same revision and cancellation checks as
// edits. A slow load or copy must never publish over a newer project.
public sealed partial class ProjectAudioSession
{
    /// <summary>A clip export sees only one asset, but must protect the entire editing session.</summary>
    public Task CheckExportAsync(string path, ProjectClipboard? clipboard, CancellationToken token = default) =>
        CheckDestinationAsync(path, clipboard, token);

    private async Task CheckDestinationAsync(string path, ProjectClipboard? clipboard, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);

        // Capture immutable metadata before leaving the control thread. History
        // frequently shares one asset array across hundreds of mix edits.
        var snapshots = _session.History.Select(p => p.Assets).Distinct().ToArray();
        var copied = clipboard?.SourcePaths ?? [];
        var revision = _session.Revision;
        await Task.Run(() =>
        {
            var paths = snapshots.SelectMany(assets => assets).Select(asset => asset.Path).Concat(copied);
            // A save creates portable copies without redirecting the live
            // asset paths. Protect those files too, including through links.
            PortableMedia.CheckDestination(path, paths, token);
        }, token);

        EnsureCurrent(revision, token);
    }

    public Task OpenFileAsync(IProjectStore store, string path, CancellationToken cancellationToken = default,
        IProgress<double>? progress = null) => PrepareAsync(cancellationToken, async (revision, token) =>
    {
        _engine.Transport.Pause();
        var project = await store.LoadAsync(path, token);
        EnsureCurrent(revision, token);
        await OpenCoreAsync(project, revision, token, progress);
    });

    public Task OpenAsync(AudioProject project, Action onOpened, CancellationToken cancellationToken = default,
        IProgress<double>? progress = null) => PrepareAsync(cancellationToken, async (revision, token) =>
    {
        await OpenCoreAsync(project, revision, token, progress);
        onOpened();
    });

    private async Task OpenCoreAsync(AudioProject project, long revision, CancellationToken token, IProgress<double>? progress)
    {
        project.Validate();
        using var batch = await _engine.Media.StageAsync(project, project.SampleRate, false, token, progress);
        using var change = await PrepareChangeAsync(project, revision, token, batch.Buffers, replace: true);
        _session.Open(project, change.Publish);
    }

    /// <summary>Never mark a newer edit as saved when an older snapshot finishes writing.</summary>
    public Task SaveAsync(IProjectStore store, string path, CancellationToken token = default) =>
        SaveAsync(store, path, null, token);

    public async Task SaveAsync(IProjectStore store, string path, ProjectClipboard? clipboard, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var snapshot = _session.Project;
        await CheckDestinationAsync(path, clipboard, token);
        await store.SaveAsync(snapshot, path, token);

        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!ReferenceEquals(snapshot, _session.Project))
            throw new InvalidOperationException("The saved copy predates the latest edits. Save again to include them.");

        _session.MarkSaved();
    }

    /// <summary>Reuse identical project media or copy a new external original before decoding.</summary>
    public Task ImportFileAsync(string workspace, string path, Guid? track, CancellationToken cancellationToken = default,
        IProgress<long>? progress = null) => ImportFilesAsync(workspace, [path], track, cancellationToken, null, progress);

    public Task ImportFilesAsync(string workspace, IReadOnlyList<string> paths, Guid? track, CancellationToken cancellationToken,
        IProgress<double>? progress = null, IProgress<long>? frames = null) => PrepareAsync(cancellationToken, async (revision, token) =>
    {
        if (paths.Count == 0) return;
        var files = paths.ToArray();
        _engine.Transport.Pause();
        var at = _engine.Transport.Position;
        var project = _session.Project;
        var created = new List<(Guid Id, string Path)>();
        var assets = new AudioAsset[files.Length];
        try
        {
            // Compare in picker order, including earlier originals in this batch.
            // This prevents duplicate copies and decodes before starting workers.
            await Task.Run(async () =>
            {
                var candidates = project.Assets.ToList();
                for (var i = 0; i < files.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var count = created.Count;
                    assets[i] = await ImportMedia.StageAsync(workspace, files[i], candidates, created, token);
                    if (created.Count > count) candidates.Add(assets[i]);
                }
            }, token);

            EnsureCurrent(revision, token);
            if (files.Length == 1)
            {
                await ImportCoreAsync(assets[0].Path, track, at, Path.GetFileNameWithoutExtension(files[0]),
                    revision, token, frames, created.Count == 0 ? assets[0] : null);
                return;
            }

            using var batch = await _engine.Media.StageImportsAsync(created, project.MixFormat(), token, progress);
            EnsureCurrent(revision, token);
            var next = track is null ? ProjectEdits.AddTrack(project) : project;
            var target = track ?? next.Tracks[^1].Id;
            for (var i = 0; i < files.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var asset = assets[i];
                if (batch.Buffers.TryGetValue(asset.Id, out var buffer)) asset = asset with { FrameCount = buffer.FrameCount };
                next = ProjectEdits.Import(next, asset, Path.GetFileNameWithoutExtension(files[i]), target, at);
                at = checked(at + asset.FrameCount);
            }

            using var change = await PrepareChangeAsync(next, revision, token, batch.Buffers);
            _session.Apply("Import audio", next, change.Publish);
        }
        catch
        {
            // A Changed subscriber can throw after publication. Never delete an
            // original that is already referenced by the committed project.
            foreach (var (_, owned) in created)
                if (!_session.Project.Assets.Any(a => a.Path == owned)) File.Delete(owned);
            throw;
        }
    });

    /// <summary>Import existing managed media without copying or deleting the source on failure.</summary>
    public Task ImportAsync(string path, Guid? track, long at, string name, CancellationToken cancellationToken = default,
        IProgress<long>? progress = null) => PrepareAsync(cancellationToken, (revision, token) =>
            ImportCoreAsync(path, track, at, name, revision, token, progress));

    private async Task ImportCoreAsync(string path, Guid? track, long at, string name, long revision,
        CancellationToken token, IProgress<long>? progress, AudioAsset? existing = null)
    {
        var project = _session.Project;
        using var buffer = existing is null
            ? await _engine.Media.DecodeAsync(path, project.MixFormat(), token, progress)
            : null;
        EnsureCurrent(revision, token);

        var asset = existing ?? new AudioAsset(Guid.NewGuid(), path, buffer!.FrameCount);
        var target = track is null ? ProjectEdits.AddTrack(project) : project;
        var next = ProjectEdits.Import(target, asset, name, track ?? target.Tracks[^1].Id, at);
        var staged = buffer is null ? null : new Dictionary<Guid, AudioBuffer> { [asset.Id] = buffer };

        using var change = await PrepareChangeAsync(next, revision, token, staged);
        _session.Apply("Import audio", next, change.Publish);
    }
}
