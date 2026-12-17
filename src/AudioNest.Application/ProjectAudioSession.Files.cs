using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Application;

// File operations participate in the same revision and cancellation checks as
// edits. A slow load or copy must never publish over a newer project.
public sealed partial class ProjectAudioSession
{
    /// <summary>A clip export sees only one asset, but must protect the entire editing session.</summary>
    public async Task CheckExportAsync(string path, ProjectClipboard? clipboard, CancellationToken token = default)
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
            ExportDestination.Check(path, paths, token, static file => PortableMedia.ExpectedHash(file) is not null);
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
    public async Task SaveAsync(IProjectStore store, string path, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var snapshot = _session.Project;
        await store.SaveAsync(snapshot, path, token);

        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!ReferenceEquals(snapshot, _session.Project))
            throw new InvalidOperationException("The saved copy predates the latest edits. Save again to include them.");

        _session.MarkSaved();
    }

    /// <summary>Reuse identical project media or copy a new external original before decoding.</summary>
    public Task ImportFileAsync(string workspace, string path, Guid? track, CancellationToken cancellationToken = default,
        IProgress<long>? progress = null) => PrepareAsync(cancellationToken, async (revision, token) =>
    {
        _engine.Transport.Pause();
        var at = _engine.Transport.Position;
        var project = _session.Project;
        var name = Path.GetFileNameWithoutExtension(path);
        var owned = Path.Combine(workspace, $"{Guid.NewGuid():N}{Path.GetExtension(path)}");
        var created = false;
        try
        {
            // Match against the current snapshot only. History and clipboard
            // leases do not make their assets part of the current project.
            var existing = await Task.Run(async () =>
            {
                using var input = File.OpenRead(path);
                var match = ImportMedia.FindMatch(project, input, token);
                if (match is not null) return match;

                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(workspace);
                AudioDiskSpace.Require(workspace, input.Length, "imported media");
                await using var output = new FileStream(owned, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                created = true;
                input.Position = 0;
                await input.CopyToAsync(output, token);
                return null;
            }, token);

            EnsureCurrent(revision, token);
            await ImportCoreAsync(owned, track, at, name, revision, token, progress, existing);
        }
        catch
        {
            // A Changed subscriber can throw after publication. Never delete an
            // original that is already referenced by the committed project.
            if (created && !_session.Project.Assets.Any(a => a.Path == owned)) File.Delete(owned);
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
