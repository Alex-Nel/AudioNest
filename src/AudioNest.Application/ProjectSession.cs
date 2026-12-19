using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>UI-thread-owned editing session. History stores metadata, never sample buffers.</summary>
public sealed class ProjectSession
{
    private const int HistoryLimit = 200;
    private readonly List<(string Label, ValidatedProject Snapshot)> _undo = [];
    private readonly Stack<(string Label, ValidatedProject Snapshot)> _redo = [];
    private ValidatedProject _current = new(new AudioProject());
    private AudioProject _saved;

    /// <summary>Begin with a blank project that is already considered saved.</summary>
    public ProjectSession()
    {
        _saved = Project;
    }

    public AudioProject Project => _current.Project;
    // Saved state is an exact history snapshot; undoing back to it clears the dirty indicator.
    public bool IsDirty => !ReferenceEquals(Project, _saved);
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    // Expose the next snapshots for callers that need to inspect an undo or redo target.
    public AudioProject? UndoProject => CanUndo ? _undo[^1].Snapshot.Project : null;
    public AudioProject? RedoProject => _redo.TryPeek(out var item) ? item.Snapshot.Project : null;
    public event Action? Changed;

    // A single optional coordinator participates before mutations, never as a
    // fallible Changed observer. A saved-state notification has no audio work.
    internal Action<AudioProject>? BeforeChange { get; set; }
    internal long Revision { get; private set; }
    internal event Action? HistoryTrimmed;
    internal IEnumerable<AudioProject> History => _undo.Select(entry => entry.Snapshot.Project)
        .Concat(_redo.Select(entry => entry.Snapshot.Project)).Append(Project);

    /// <summary>Validate and commit an edit as one undoable history entry.</summary>
    public void Apply(string label, Func<AudioProject, AudioProject> edit)
        => Apply(label, edit(Project), BeforeChange);

    internal void Apply(string label, AudioProject next, Action<AudioProject>? publish)
    {
        if (next == Project)
            return;

        // Do not touch either history stack until validation succeeds.
        var snapshot = new ValidatedProject(next, _current);
        publish?.Invoke(next);
        _undo.Add((label, _current));

        // Drop the oldest entry when history is full; a new edit invalidates redo.
        var trimmed = _redo.Count > 0 || _undo.Count > HistoryLimit;
        if (_undo.Count > HistoryLimit)
            _undo.RemoveAt(0);

        _redo.Clear();
        _current = snapshot;
        Revision++;
        if (trimmed) HistoryTrimmed?.Invoke();
        Changed?.Invoke();
    }

    /// <summary>Restore the previous project snapshot and make the current one redoable.</summary>
    public void Undo() => Undo(BeforeChange);

    internal void Undo(Action<AudioProject>? publish)
    {
        if (!CanUndo) return;
        var item = _undo[^1];
        publish?.Invoke(item.Snapshot.Project);
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Push((item.Label, _current));
        _current = item.Snapshot;
        Revision++;
        Changed?.Invoke();
    }

    /// <summary>Reapply the last undone snapshot and make the current one undoable.</summary>
    public void Redo() => Redo(BeforeChange);

    internal void Redo(Action<AudioProject>? publish)
    {
        if (!_redo.TryPeek(out var item)) return;
        publish?.Invoke(item.Snapshot.Project);
        _redo.Pop();
        _undo.Add((item.Label, _current));
        _current = item.Snapshot;
        Revision++;
        Changed?.Invoke();
    }

    /// <summary>Replace the session with a validated project and reset saved state and history.</summary>
    public void Open(AudioProject project) => Open(project, BeforeChange);

    internal void Open(AudioProject project, Action<AudioProject>? publish)
    {
        var snapshot = new ValidatedProject(project);
        publish?.Invoke(project);
        _current = snapshot;
        _saved = project;
        Revision++;
        _undo.Clear();
        _redo.Clear();
        Changed?.Invoke();
    }

    /// <summary>Mark the current snapshot as the persisted version without changing history.</summary>
    public void MarkSaved()
    {
        _saved = Project;
        Changed?.Invoke();
    }
}
