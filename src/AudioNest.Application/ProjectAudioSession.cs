using AudioNest.Audio;
using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>Coordinates immutable project history and audio publication on the control thread.</summary>
public sealed partial class ProjectAudioSession : IDisposable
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
        session.HistoryTrimmed += RetireMedia;
        session.Changed += Notify;
    }

    public event Action<bool>? Changed;

    private void RetireMedia() => _engine.Media.Prune(_session.History);

    public ProjectClipboard Copy(IReadOnlySet<Guid> selected) => new(_session.Project, selected, _engine.Media);

    private ProjectClipboard.MetadataEdit BuildPaste(ProjectClipboard clipboard, int baseIndex, long frame) =>
        clipboard.Build(_session.Project, _engine.Media, Math.Clamp(baseIndex, 0, _session.Project.Tracks.Length), frame);

    public IReadOnlyList<Guid> Paste(ProjectClipboard clipboard, int baseIndex, long frame)
    {
        var edit = BuildPaste(clipboard, baseIndex, frame);
        Edit("Paste clips", _ => edit.Next, addedMedia: edit.Added);
        return edit.Inserted;
    }

    public async Task<IReadOnlyList<Guid>> PasteAsync(ProjectClipboard clipboard, int baseIndex, long frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var edit = BuildPaste(clipboard, baseIndex, frame);
        if (NeedsWorker(edit.Next, edit.Added)) await EditAsync("Paste clips", edit.Next, false, token, edit.Added);
        else Edit("Paste clips", _ => edit.Next, addedMedia: edit.Added);
        return edit.Inserted;
    }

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
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var swap = media is null ? null : _engine.Media.StagePublication(media, replace);

            // Preserve wall time across clock changes; only Open resets the cursor.
            var rateChanged = _clockRate != plan.Format.SampleRate;
            long? cursor = replace ? 0 : rateChanged
                ? ProjectSampleRate.Cursor(_engine.Transport.Position, _clockRate, plan.Format.SampleRate)
                : null;

            _engine.Publish(plan, live && !cursor.HasValue, cursor);
            swap?.Commit();
        }
        catch { plan.Dispose(); throw; }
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

    // Short edits stay synchronous. Disk scans and long native bakes use the
    // same revision-checked worker path as import, including undo and redo.
    public bool NeedsWorker(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null) =>
        _engine.NeedsWorker(project, staged);

    /// <summary>Rebuild from decoded media without changing the project, history or cursor.</summary>
    public async Task ReprocessAsync(CancellationToken token)
    {
        var project = _session.Project;
        using var change = await PrepareChangeAsync(project, _session.Revision, token,
            live: true, mode: AudioPreparation.Reprocess);
        change.Publish(project);
    }

    /// <summary>Publish a temporary mix only while its original edit is still current.</summary>
    public async Task<bool> PreviewAsync(AudioProject preview, CancellationToken token)
    {
        var revision = _session.Revision;
        using var change = await PrepareChangeAsync(preview, revision, token, live: true, mode: AudioPreparation.Transient);
        if (_disposed || token.IsCancellationRequested || revision != _session.Revision ||
            _engine.State.Recording.Status != RecordingStatus.Idle) return false;

        change.Publish(preview);
        return true;
    }

    public Task EditAsync(string label, AudioProject next, bool live, CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, AudioBuffer>? staged = null) => PrepareAsync(cancellationToken, async (revision, token) =>
    {
        if (next == _session.Project) return;
        if (!live) _engine.Transport.Pause();

        using var change = await PrepareChangeAsync(next, revision, token, staged, live);
        _session.Apply(label, next, change.Publish);
    });

    public Task RestoreHistoryAsync(bool redo, CancellationToken cancellationToken) =>
        PrepareAsync(cancellationToken, async (revision, token) =>
        {
            if ((redo ? _session.RedoProject : _session.UndoProject) is not { } target) return;
            _engine.Transport.Pause();

            using var change = await PrepareChangeAsync(target, revision, token);
            if (redo) _session.Redo(change.Publish);
            else _session.Undo(change.Publish);
        });

    public void New()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var empty = ProjectEdits.AddTrack(new AudioProject());
        _session.Open(empty, p => Publish(_engine.Prepare(p), media: new Dictionary<Guid, AudioBuffer>(), replace: true));
    }

    // The newer file operation owns publication. Each operation disposes its own
    // linked token only after its decoder/worker has actually returned.
    private async Task PrepareAsync(CancellationToken caller, Func<long, CancellationToken, Task> prepare)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        caller.ThrowIfCancellationRequested();
        if (_engine.State.Recording.Status != RecordingStatus.Idle)
            throw new InvalidOperationException("Finish recording before replacing project media.");

        using var job = CancellationTokenSource.CreateLinkedTokenSource(caller);
        _preparation?.Cancel();
        _preparation = job;
        try { await prepare(_session.Revision, job.Token); }
        finally { if (ReferenceEquals(_preparation, job)) _preparation = null; }
    }

    public Task ChangeSampleRateAsync(int rate, CancellationToken cancellationToken = default,
        IProgress<double>? progress = null) => PrepareAsync(cancellationToken, async (revision, token) =>
    {
        ProjectSampleRate.Validate(rate);
        var project = _session.Project;
        if (project.SampleRate == rate) return;
        _engine.Transport.Pause();

        using var batch = await _engine.Media.StageAsync(project, rate, true, token, progress);
        var staged = batch.Buffers;
        EnsureCurrent(revision, token);

        var next = ProjectSampleRate.Change(project, rate, staged.ToDictionary(p => p.Key, p => p.Value.FrameCount));
        using var change = await PrepareChangeAsync(next, revision, token, staged);
        _session.Apply("Change project sample rate", next, change.Publish);
    });

    // Validate the revision on both sides of the worker boundary. The pending
    // change owns the graph until ProjectSession invokes its publication hook.
    private async Task<PreparedChange> PrepareChangeAsync(AudioProject project, long revision, CancellationToken token,
        IReadOnlyDictionary<Guid, AudioBuffer>? media = null, bool live = false, bool replace = false,
        AudioPreparation mode = AudioPreparation.Edit)
    {
        EnsureCurrent(revision, token);
        var plan = await _engine.PrepareAsync(project, media, token, mode);
        return new PreparedChange(this, plan, revision, token, media, live, replace);
    }

    private sealed class PreparedChange(ProjectAudioSession owner, RenderPlan plan, long revision,
        CancellationToken token, IReadOnlyDictionary<Guid, AudioBuffer>? media, bool live, bool replace) : IDisposable
    {
        private bool _transferred;

        public void Publish(AudioProject _)
        {
            owner.EnsureCurrent(revision, token);
            // Publish consumes the plan even on hardware failure. A later
            // Changed observer throwing must not dispose the installed graph.
            _transferred = true;
            owner.Publish(plan, live, media, replace);
        }

        public void Dispose()
        {
            if (!_transferred) plan.Dispose();
        }
    }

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
        _session.HistoryTrimmed -= RetireMedia;
        _session.Changed -= Notify;
        _preparation?.Cancel();
    }
}
