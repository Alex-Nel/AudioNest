using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>UI-thread-owned editing session. History stores metadata, never sample buffers.</summary>
public sealed class ProjectSession
{
    private const int HistoryLimit = 200;
    private readonly List<(string Label, AudioProject Project)> _undo = [];
    private readonly Stack<(string Label, AudioProject Project)> _redo = [];
    private AudioProject _saved;

    /// <summary>Begin with a blank project that is already considered saved.</summary>
    public ProjectSession()
    {
        Project = new AudioProject();
        _saved = Project;
    }

    public AudioProject Project { get; private set; }
    // Saved state is an exact history snapshot; undoing back to it clears the dirty indicator.
    public bool IsDirty => !ReferenceEquals(Project, _saved);
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    // Expose the next snapshots for callers that need to inspect an undo or redo target.
    public AudioProject? UndoProject => CanUndo ? _undo[^1].Project : null;
    public AudioProject? RedoProject => _redo.TryPeek(out var item) ? item.Project : null;
    public event Action? Changed;

    /// <summary>Validate and commit an edit as one undoable history entry.</summary>
    public void Apply(string label, Func<AudioProject, AudioProject> edit)
    {
        var next = edit(Project);
        if (next == Project)
            return;

        // Do not touch either history stack until validation succeeds.
        next.Validate();
        _undo.Add((label, Project));

        // Drop the oldest entry when history is full; a new edit invalidates redo.
        if (_undo.Count > HistoryLimit)
            _undo.RemoveAt(0);
            
        _redo.Clear();
        Project = next;
        Changed?.Invoke();
    }

    /// <summary>Restore the previous project snapshot and make the current one redoable.</summary>
    public void Undo()
    {
        if (!CanUndo) return;
        var item = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Push((item.Label, Project));
        Project = item.Project;
        Changed?.Invoke();
    }

    /// <summary>Reapply the last undone snapshot and make the current one undoable.</summary>
    public void Redo()
    {
        if (!_redo.TryPop(out var item)) return;
        _undo.Add((item.Label, Project));
        Project = item.Project;
        Changed?.Invoke();
    }

    /// <summary>Replace the session with a validated project and reset saved state and history.</summary>
    public void Open(AudioProject project)
    {
        project.Validate();
        Project = _saved = project;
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
