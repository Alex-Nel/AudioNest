using System.Collections.ObjectModel;
using System.ComponentModel;
using AudioNest.Domain;

namespace AudioNest.Desktop;

/// <summary>Owns a permanent properties section and ordered, typed effect editors.
/// Editors remain stable across clock/selection notifications and parameter changes.</summary>
public sealed class ClipInspectorViewModel : INotifyPropertyChanged
{
    private readonly MainViewModel _owner;
    internal MainViewModel Owner => _owner;
    private EffectTarget? _target;
    private readonly Dictionary<EffectTarget, List<ClipEffectEditorViewModel>> _editors = [];

    public ClipInspectorViewModel(MainViewModel owner)
    {
        _owner = owner;
        Properties = new ClipPropertiesViewModel(owner);
    }

    public ClipPropertiesViewModel Properties { get; }
    public string Title => _owner.IsTrackFocused ? "Track Inspector" : "Clip Inspector";
    public string SelectionText => _owner.IsTrackFocused && _owner.SelectedTrack is { } track
        ? $"{track.Clips.Length} {(track.Clips.Length == 1 ? "clip" : "clips")} · {track.Layout}"
        : _owner.SelectedClip is { } clip
        ? $"Length: {(double)clip.Length / _owner.DisplayProject.SampleRate:0.000} s\nSource in: {(double)clip.SourceOffset / _owner.DisplayProject.SampleRate:0.000} s"
        : "Select a clip or track to inspect its properties and effects.";
    public bool HasClip => _owner.HasSelectedClip;
    public ObservableCollection<ClipEffectEditorViewModel> Effects { get; } = [];
    public bool HasEffects => Effects.Count > 0;
    public bool ShowProperties { get; set; } = true;
    public IEnumerable<ClipEffectEditorViewModel> AllEditors => Effects.SelectMany(e => e is PackageEffectEditorViewModel package
        ? new[] { e }.Concat(package.Effects) : new[] { e });
    public bool Contains(ClipEffectEditorViewModel editor) => AllEditors.Contains(editor);
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Discard editors and pending adjustments when replacing the project.</summary>
    public void Reset()
    {
        foreach (var editor in Effects) editor.CancelAdjustment();
        Effects.Clear();
        _editors.Clear();
        _target = null;
    }

    /// <summary>Reconcile editor objects against effect identities and package membership.</summary>
    public void Refresh()
    {
        var clip = _owner.SelectedClip;
        var track = _owner.IsTrackFocused ? _owner.SelectedTrack : null;
        var target = _owner.FocusedTarget;
        var effects = track?.Effects ?? clip?.Effects ?? [];
        var previous = AllEditors.ToArray();

        if (_target != target)
            foreach (var editor in previous) editor.CancelAdjustment();

        // Describe the root and package children first, then match/reparent editors in a second phase.
        var nodes = new List<EditorNode>();
        for (var i = 0; i < effects.Length; i++)
        {
            nodes.Add(new(effects[i], null, i));
            if (effects[i].Package is { } package)
                for (var child = 0; child < package.Effects.Length; child++)
                    nodes.Add(new(package.Effects[child], package.InstanceId, child));
        }

        var used = new HashSet<ClipEffectEditorViewModel>();
        if (target is { } selected)
        {
            if (!_editors.TryGetValue(selected, out var pool)) _editors[selected] = pool = [];

            // Reserve identities throughout the whole tree before same-slot
            // revision fallback. Reparenting must retain the exact leaf editor.
            foreach (var node in nodes)
            {
                node.Editor = pool.FirstOrDefault(e => !used.Contains(e) && e.Matches(node.Spec));
                if (node.Editor is { } match) used.Add(match);
            }

            foreach (var node in nodes)
            {
                if (node.Editor is not null) continue;
                var editor = _target == target && node.Spec.Kind != EffectKind.Package
                    ? previous.FirstOrDefault(e => e.ParentPackageId == node.Parent && e.Index == node.Index &&
                        (e.Kind == node.Spec.Kind || e is NoiseReductionEffectEditorViewModel &&
                            node.Spec.Kind is EffectKind.NoiseReduction or EffectKind.RNNoise) && !used.Contains(e)) : null;
                editor ??= ClipEffectEditorFactory.Create(_owner, selected.Id, node.Index, node.Spec, selected.IsTrack);
                if (!pool.Contains(editor)) pool.Add(editor);
                node.Editor = editor;
                used.Add(editor);
            }
        }

        foreach (var editor in previous)
            if (!used.Contains(editor)) editor.CancelAdjustment();

        foreach (var node in nodes)
        {
            node.Editor!.Index = node.Index;
            node.Editor.ParentPackageId = node.Parent;
        }

        Reconcile(Effects, nodes.Where(n => n.Parent is null).Select(n => n.Editor!).ToArray());
        foreach (var node in nodes.Where(n => n.Spec.Package is not null))
            Reconcile(((PackageEffectEditorViewModel)node.Editor!).Effects, nodes.Where(n => n.Parent == node.Spec.Package!.InstanceId).Select(n => n.Editor!).ToArray());

        _target = target;
        foreach (var node in nodes) node.Editor!.Refresh(node.Spec);
        Properties.Refresh(clip, track);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    private sealed class EditorNode(EffectSpec spec, Guid? parent, int index)
    {
        public EffectSpec Spec { get; } = spec;
        public Guid? Parent { get; } = parent;
        public int Index { get; } = index;
        public ClipEffectEditorViewModel? Editor { get; set; }
    }

    /// <summary>Move surviving editors into order instead of resetting focused controls.</summary>
    private static void Reconcile(ObservableCollection<ClipEffectEditorViewModel> collection, ClipEffectEditorViewModel[] next)
    {
        // Move surviving objects instead of resetting the collection, preserving focused controls.
        for (var i = 0; i < next.Length; i++)
        {
            var old = collection.IndexOf(next[i]);
            if (old < 0) collection.Insert(i, next[i]);
            else if (old != i) collection.Move(old, i);
        }

        while (collection.Count > next.Length) collection.RemoveAt(collection.Count - 1);
    }
}
