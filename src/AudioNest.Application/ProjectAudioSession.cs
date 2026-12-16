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
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            using var swap = media is null ? null : _engine.Media.StagePublication(media, replace);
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
    public bool NeedsWorker(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null)
    {
        static bool Scans(IEnumerable<EffectSpec> chain) =>
            EffectPackages.Active(chain).Any(e => e.Kind is EffectKind.Normalizer or EffectKind.Plugin);
        var format = new PcmFormat(project.SampleRate, 2);
        var limit = _engine.Media.Storage.AssetLimit / 8;
        foreach (var track in project.Tracks)
        {
            var scanTrack = Scans(track.Effects);
            if (scanTrack && project.Duration > limit) return true;
            foreach (var clip in track.Clips)
            {
                if (!scanTrack && !Scans(clip.Effects)) continue;
                if (clip.Length > limit) return true;
                var buffer = staged is not null && staged.TryGetValue(clip.AssetId, out var added)
                    ? added : _engine.Media[clip.AssetId, format];
                if (buffer.IsDiskBacked) return true;
            }
        }
        return false;
    }

    public Task EditAsync(string label, AudioProject next, bool live, CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, AudioBuffer>? staged = null) => PrepareAsync(cancellationToken, async token =>
    {
        if (next == _session.Project) return;
        if (!live) _engine.Transport.Pause();
        var revision = _session.Revision;
        var plan = await _engine.PrepareAsync(next, staged, token);
        EnsureCurrent(revision, token, plan);
        _session.Apply(label, next, _ => Publish(plan, live, staged));
    });

    public Task RestoreHistoryAsync(bool redo, CancellationToken cancellationToken) =>
        PrepareAsync(cancellationToken, async token =>
        {
            if ((redo ? _session.RedoProject : _session.UndoProject) is not { } target) return;
            _engine.Transport.Pause();
            var revision = _session.Revision;
            var plan = await _engine.PrepareAsync(target, cancellationToken: token);
            EnsureCurrent(revision, token, plan);
            if (redo) _session.Redo(_ => Publish(plan));
            else _session.Undo(_ => Publish(plan));
        });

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
        using var batch = new StagedMedia(await _engine.Media.StageAsync(project, rate, true, token, progress));
        var staged = batch.Buffers;
        EnsureCurrent(revision, token);
        var next = ProjectSampleRate.Change(project, rate, staged.ToDictionary(p => p.Key, p => p.Value.FrameCount));
        var plan = await _engine.PrepareAsync(next, staged, token);
        EnsureCurrent(revision, token, plan);
        _session.Apply("Change project sample rate", next, _ => Publish(plan, media: staged));
    });

    public Task OpenAsync(AudioProject project, Action onOpened, CancellationToken cancellationToken = default,
        IProgress<double>? progress = null) => PrepareAsync(cancellationToken, async token =>
    {
        var revision = _session.Revision;
        project.Validate();
        using var batch = new StagedMedia(await _engine.Media.StageAsync(project, project.SampleRate, false, token, progress));
        var staged = batch.Buffers;
        EnsureCurrent(revision, token);
        var plan = await _engine.PrepareAsync(project, staged, token);
        EnsureCurrent(revision, token, plan);
        _session.Open(project, _ => Publish(plan, media: staged, replace: true));
        onOpened();
    });

    private sealed class StagedMedia(IReadOnlyDictionary<Guid, AudioBuffer> buffers) : IDisposable
    {
        public IReadOnlyDictionary<Guid, AudioBuffer> Buffers => buffers;
        public void Dispose()
        {
            foreach (var buffer in buffers.Values) buffer.Dispose();
        }
    }

    public Task ImportAsync(string path, Guid? track, long at, string name, CancellationToken cancellationToken = default,
        IProgress<long>? progress = null)
        => PrepareAsync(cancellationToken, async token =>
    {
        var revision = _session.Revision;
        var project = _session.Project;
        var format = new PcmFormat(project.SampleRate, 2);
        using var buffer = await _engine.Media.DecodeAsync(path, format, token, progress);
        EnsureCurrent(revision, token);
        var asset = new AudioAsset(Guid.NewGuid(), path, buffer.FrameCount);
        var target = track is null ? ProjectEdits.AddTrack(project) : project;
        var next = ProjectEdits.Import(target, asset, name, track ?? target.Tracks[^1].Id, at);
        var staged = new Dictionary<Guid, AudioBuffer> { [asset.Id] = buffer };
        var plan = await _engine.PrepareAsync(next, staged, token);
        EnsureCurrent(revision, token, plan);
        _session.Apply("Import audio", next, _ => Publish(plan, media: staged));
    });

    private void EnsureCurrent(long revision, CancellationToken cancellationToken, RenderPlan? prepared = null)
    {
        if (_disposed || cancellationToken.IsCancellationRequested || _session.Revision != revision) prepared?.Dispose();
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
