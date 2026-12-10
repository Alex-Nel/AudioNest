using System.ComponentModel;
using AudioNest.Domain;

namespace AudioNest.Desktop;

/// <summary>Common section lifecycle only. Multi-parameter effects derive
/// directly from this class and supply their own view and parameter properties.</summary>
public abstract class ClipEffectEditorViewModel : INotifyPropertyChanged
{
    protected readonly MainViewModel Owner;
    protected EffectSpec Spec;
    private EffectSpec? _preview;
    private readonly HashSet<EffectSpec> _versions = new(ReferenceEqualityComparer.Instance);
    private bool _isExpanded = true;
    private bool _isReordering;
    protected EffectSpec Current => _preview ?? Spec;

    /// <summary>Capture the effect target and identity for stale-editor protection.</summary>
    protected ClipEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false)
    {
        Owner = owner;
        ClipId = clip;
        Target = new(clip, isTrack);
        Index = index;
        Spec = spec;
        _versions.Add(spec);
        Remove = new(() => Commit(null), () => CanEdit);
    }

    // Index alone is not identity: reordering, undo and package moves can all change it.
    public Guid ClipId { get; }
    public EffectTarget Target { get; }
    public int Index { get; internal set; }
    internal EffectSpec Description => Spec;
    internal bool Matches(EffectSpec spec) => _versions.Contains(spec) || Spec.Package is { } package && spec.Package?.InstanceId == package.InstanceId;
    public Guid? ParentPackageId { get; internal set; }
    public bool IsPackageChild => ParentPackageId is not null;
    public bool IsPackage => Kind == EffectKind.Package;
    public string HeaderSummary => this is PackageEffectEditorViewModel package ? package.Summary : "";
    public string HeaderDescription => this is PackageEffectEditorViewModel package ? package.DescriptionText : "";
    public bool HasHeaderDescription => !string.IsNullOrWhiteSpace(HeaderDescription);
    public string EnabledHint => $"{(Enabled ? "Bypass" : "Enable")} {Name}";
    public EffectKind Kind => Spec.Kind;
    public abstract string Name { get; }
    public bool CanEdit => Owner.HasEffectTarget && Owner.FocusedTarget == Target && Owner.Inspector.Contains(this);
    public IReadOnlyList<EffectParameterViewModel> Parameters { get; protected set; } = [];

    public bool Enabled
    {
        get => !Spec.Bypassed;
        set { if (CanEdit && value != Enabled) Commit(Spec with { Bypassed = !value }); }
    }

    public UiCommand Remove { get; }
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            Changed();
        }
    }

    public string ExpansionGlyph => IsExpanded ? "▾" : "▸";
    public string ExpansionHint => $"{(IsExpanded ? "Collapse" : "Expand")} {Name}";
    public string RemoveHint => $"Remove {Name}";
    public bool IsReordering
    {
        get => _isReordering;
        internal set
        {
            if (_isReordering != value)
            {
                _isReordering = value;
                Changed();
            }
        }
    }

    /// <summary>Reorder an effect within its current root or package chain.</summary>
    public void MoveTo(int index)
    {
        if (CanEdit) Owner.ReorderEffect(Target, Index, Spec, index, ParentPackageId);
    }

    /// <summary>Move an effect into or out of a package at an insertion point.</summary>
    public void MoveToContainer(Guid? packageId, int insertion)
    {
        if (CanEdit) Owner.MoveEffect(Target, ParentPackageId, Index, Spec, packageId, insertion);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Notify bound controls and all parameter rows of editor changes.</summary>
    protected void Changed()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        foreach (var parameter in Parameters) parameter.Refresh();
    }

    /// <summary>Publish a replacement only while this editor still targets the active effect.</summary>
    protected void Commit(EffectSpec? replacement)
    {
        if (CanEdit) Owner.ChangeEffect(Target, Index, Spec, replacement, ParentPackageId);
    }

    internal double Read(Func<EffectSpec, float> read) => read(Current);

    /// <summary>Preview a parameter during a drag or commit it immediately otherwise.</summary>
    internal void Set(Func<EffectSpec, float, EffectSpec> change, float value)
    {
        if (!CanEdit) return;
        var next = change(Current, value);
        if (next == Current) return;
        if (_preview is not null)
        {
            _preview = next;
            Owner.PreviewEffect(Target, Index, Spec, next, ParentPackageId);
            Changed();
        }
        else Commit(next);
    }

    // During a drag the project stays untouched. Release commits once; cancellation restores its graph.
    public void BeginAdjustment()
    {
        if (CanEdit) _preview = Spec;
    }

    /// <summary>Discard a preview and restore the committed audio graph.</summary>
    public virtual void CancelAdjustment()
    {
        if (_preview is null) return;
        _preview = null;
        Owner.RestoreMixPreview();
        Changed();
    }

    /// <summary>Commit the final preview once, or restore audio if the target changed.</summary>
    public void EndAdjustment()
    {
        var next = _preview;
        _preview = null;
        if (next is not null)
        {
            if (CanEdit) Commit(next);
            else Owner.RestoreMixPreview();
        }
        Changed();
    }

    /// <summary>Remember a new immutable revision without losing this editor's UI state.</summary>
    public virtual void Refresh(EffectSpec spec)
    {
        _versions.Add(spec);
        Spec = spec;
        Changed();
        Remove.Refresh();
    }
}
