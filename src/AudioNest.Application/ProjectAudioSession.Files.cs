using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Application;

// File operations participate in the same revision and cancellation checks as
// edits. A slow load or copy must never publish over a newer project.
public sealed partial class ProjectAudioSession
{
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

    /// <summary>Copy an external original before decoding. Recordings already belong to the workspace.</summary>
    public Task ImportFileAsync(string workspace, string path, Guid? track, CancellationToken cancellationToken = default,
        IProgress<long>? progress = null) => PrepareAsync(cancellationToken, async (revision, token) =>
    {
        _engine.Transport.Pause();
        var at = _engine.Transport.Position;
        Directory.CreateDirectory(workspace);
        var owned = Path.Combine(workspace, $"{Guid.NewGuid():N}{Path.GetExtension(path)}");
        var created = false;
        try
        {
            await using (var input = File.OpenRead(path))
            {
                AudioDiskSpace.Require(workspace, input.Length, "imported media");
                await using var output = new FileStream(owned, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
                created = true;
                await input.CopyToAsync(output, token);
            }

            EnsureCurrent(revision, token);
            await ImportCoreAsync(owned, track, at, Path.GetFileNameWithoutExtension(path), revision, token, progress);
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
        CancellationToken token, IProgress<long>? progress)
    {
        var project = _session.Project;
        using var buffer = await _engine.Media.DecodeAsync(path, project.MixFormat(), token, progress);
        EnsureCurrent(revision, token);

        var asset = new AudioAsset(Guid.NewGuid(), path, buffer.FrameCount);
        var target = track is null ? ProjectEdits.AddTrack(project) : project;
        var next = ProjectEdits.Import(target, asset, name, track ?? target.Tracks[^1].Id, at);
        var staged = new Dictionary<Guid, AudioBuffer> { [asset.Id] = buffer };

        using var change = await PrepareChangeAsync(next, revision, token, staged);
        _session.Apply("Import audio", next, change.Publish);
    }
}
