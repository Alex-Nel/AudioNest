using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Application;

/// <summary>Coordinates immutable project history and audio publication on the control thread.</summary>
public sealed class ProjectAudioSession : IDisposable
{
    private readonly ProjectSession _session;
    private readonly IAudioEngine _engine;
    private int _clockRate;
    private bool _disposed;
    private CancellationTokenSource? _preparation;

    public ProjectAudioSession(ProjectSession session, IAudioEngine engine)
    {
        _session = session;
        _engine = engine;
        _clockRate = session.Project.SampleRate;
        if (session.BeforeChange is not null) throw new InvalidOperationException("Project already has an audio coordinator.");
        session.BeforeChange = PublishDirect;
        session.Changed += Notify;
    }

    public event Action<bool>? Changed;

    public ProjectClipboard Copy(IReadOnlySet<Guid> selected) => new(_session.Project, selected, _engine.Media);

    public IReadOnlyList<Guid> Paste(ProjectClipboard clipboard, int baseIndex, long frame) =>
        clipboard.Paste(this, _session.Project, _engine.Media, Math.Clamp(baseIndex, 0, _session.Project.Tracks.Length), frame);

    private void Notify()
    {
        var rateChanged = _clockRate != _session.Project.SampleRate;
        _clockRate = _session.Project.SampleRate;
        Changed?.Invoke(rateChanged);
    }

    private void PublishDirect(AudioProject project) => Publish(_engine.Prepare(project));

    // Called after validation but before history or metadata changes. Hardware release
    // is the last fallible step; a failed release leaves the old graph and index intact.
    private void Publish(RenderPlan plan, bool live = false, IReadOnlyDictionary<Guid, AudioBuffer>? media = null,
        bool replace = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var swap = media is null ? null : _engine.Media.StagePublication(media, replace);
        var rateChanged = _clockRate != plan.Format.SampleRate;
        long? cursor = replace ? 0 : rateChanged
            ? ProjectSampleRate.Cursor(_engine.Transport.Position, _clockRate, plan.Format.SampleRate)
            : null;
        _engine.Publish(plan, live && !cursor.HasValue, cursor);
        swap?.Invoke();
    }

    public void Edit(string name, Func<AudioProject, AudioProject> edit, bool keepPlaying = false,
        IReadOnlyDictionary<Guid, AudioBuffer>? addedMedia = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!keepPlaying) _engine.Transport.Pause();
        var next = edit(_session.Project);
        _session.Apply(name, next, p => Publish(_engine.Prepare(p, addedMedia), keepPlaying, addedMedia));
    }

    public void RestoreHistory(bool redo)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!(redo ? _session.CanRedo : _session.CanUndo)) return;
        _engine.Transport.Pause();
        if (redo) _session.Redo();
        else _session.Undo();
    }

    public void New()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var empty = ProjectEdits.AddTrack(new AudioProject());
        _session.Open(empty, p => Publish(_engine.Prepare(p), media: new Dictionary<Guid, AudioBuffer>(), replace: true));
    }

    // The newer file operation owns publication. Each operation disposes its own
    // linked token only after its decoder/worker has actually returned.
    private async Task PrepareAsync(CancellationToken caller, Func<CancellationToken, Task> prepare)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        caller.ThrowIfCancellationRequested();
        if (_engine.State.Recording.Status != RecordingStatus.Idle)
            throw new InvalidOperationException("Finish recording before replacing project media.");
        using var job = CancellationTokenSource.CreateLinkedTokenSource(caller);
        _preparation?.Cancel();
        _preparation = job;
        try { await prepare(job.Token); }
        finally { if (ReferenceEquals(_preparation, job)) _preparation = null; }
    }

    public Task ChangeSampleRateAsync(int rate, CancellationToken cancellationToken = default,
        IProgress<double>? progress = null) => PrepareAsync(cancellationToken, async token =>
    {
        ProjectSampleRate.Validate(rate);
        var revision = _session.Revision;
        var project = _session.Project;
        if (project.SampleRate == rate) return;
        _engine.Transport.Pause();
        var staged = await _engine.Media.StageAsync(project, rate, true, token, progress);
        EnsureCurrent(revision, token);
        var next = ProjectSampleRate.Change(project, rate, staged.ToDictionary(p => p.Key, p => p.Value.FrameCount));
        var plan = await _engine.PrepareAsync(next, staged, token);
        EnsureCurrent(revision, token);
        _session.Apply("Change project sample rate", next, _ => Publish(plan, media: staged));
    });

    public Task OpenAsync(AudioProject project, Action onOpened, CancellationToken cancellationToken = default,
        IProgress<double>? progress = null) => PrepareAsync(cancellationToken, async token =>
    {
        var revision = _session.Revision;
        var staged = await _engine.Media.StageAsync(project, project.SampleRate, false, token, progress);
        EnsureCurrent(revision, token);
        var plan = await _engine.PrepareAsync(project, staged, token);
        EnsureCurrent(revision, token);
        _session.Open(project, _ => Publish(plan, media: staged, replace: true));
        onOpened();
    });

    public Task ImportAsync(string path, Guid? track, long at, string name, CancellationToken cancellationToken = default)
        => PrepareAsync(cancellationToken, async token =>
    {
        var revision = _session.Revision;
        var project = _session.Project;
        var format = new PcmFormat(project.SampleRate, 2);
        var buffer = await _engine.Media.DecodeAsync(path, format, token);
        EnsureCurrent(revision, token);
        var asset = new AudioAsset(Guid.NewGuid(), path, buffer.FrameCount);
        var target = track is null ? ProjectEdits.AddTrack(project) : project;
        var next = ProjectEdits.Import(target, asset, name, track ?? target.Tracks[^1].Id, at);
        var staged = new Dictionary<Guid, AudioBuffer> { [asset.Id] = buffer };
        var plan = await _engine.PrepareAsync(next, staged, token);
        EnsureCurrent(revision, token);
        _session.Apply("Import audio", next, _ => Publish(plan, media: staged));
    });

    private void EnsureCurrent(long revision, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (_session.Revision != revision)
            throw new InvalidOperationException("Project changed during audio preparation.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.BeforeChange = null;
        _session.Changed -= Notify;
        _preparation?.Cancel();
    }
}
