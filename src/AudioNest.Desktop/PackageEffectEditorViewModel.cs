using System.Collections.ObjectModel;
using AudioNest.Domain;
using AudioNest.Plugins;

namespace AudioNest.Desktop;

public enum PackageAction { Reset, SaveAsNew, UpdateSaved, Ungroup, Remove }

public sealed class PackageEffectEditorViewModel : ClipEffectEditorViewModel
{
    private readonly List<ClipEffectEditorViewModel> _pool = [];
    public PackageEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, clip, index, spec, isTrack) { }
    public AppliedEffectPackage Package => Spec.Package!;
    public override string Name => Package.Saved.Name;
    public string DescriptionText => Package.Saved.Description;
    public ObservableCollection<ClipEffectEditorViewModel> Effects { get; } = [];
    public EffectPackageDefinition SavedDefinition => Owner.Packages.Find(Package.Saved.Id) ?? Package.Saved;
    public bool IsModified => !Package.Effects.AsSpan().SequenceEqual(SavedDefinition.Effects.AsSpan());
    public string Summary => $"{Package.Effects.Length} {(Package.Effects.Length == 1 ? "effect" : "effects")}{(IsModified ? " · Modified" : "")}";
    public bool HasLibraryEntry => Owner.Packages.Find(Package.Saved.Id) is not null;
    public void AddEffect(EffectKind kind) { if (CanEdit) Owner.AddEffect(kind, Package.InstanceId); }
    public void AddPlugin(PluginRegistration plugin) { if (CanEdit) Owner.AddPlugin(plugin, Package.InstanceId); }
    public void Request(PackageAction action) => Owner.RequestPackageAction(this, action);
    public void ResetToSaved()
    {
        if (!CanEdit) return;
        var saved = SavedDefinition;
        Commit(Spec with { Package = Package with { Saved = saved, Effects = EffectPackages.Copy(saved.Effects) } });
    }
    public void Ungroup() => Owner.UngroupPackage(this);
    public override void CancelAdjustment()
    {
        foreach (var editor in Effects) editor.CancelAdjustment();
        base.CancelAdjustment();
    }
    public override void Refresh(EffectSpec spec)
    {
        var previous = Effects.ToArray();
        var used = new HashSet<ClipEffectEditorViewModel>();
        var next = new ClipEffectEditorViewModel[spec.Package!.Effects.Length];
        for (var i = 0; i < next.Length; i++)
        {
            var child = spec.Package.Effects[i];
            var editor = _pool.FirstOrDefault(e => !used.Contains(e) && e.Matches(child));
            if (editor is not null) { next[i] = editor; used.Add(editor); }
        }
        for (var i = 0; i < next.Length; i++)
        {
            if (next[i] is not null) continue;
            var child = spec.Package.Effects[i];
            var editor = i < previous.Length && previous[i].Kind == child.Kind && !used.Contains(previous[i])
                ? previous[i] : ClipEffectEditorFactory.Create(Owner, ClipId, i, child, Target.IsTrack);
            if (!_pool.Contains(editor)) _pool.Add(editor);
            next[i] = editor;
            used.Add(editor);
        }
        foreach (var editor in previous)
            if (!used.Contains(editor)) editor.CancelAdjustment();
        for (var i = 0; i < next.Length; i++)
        {
            var editor = next[i];
            editor.Index = i;
            editor.ParentPackageId = spec.Package.InstanceId;
            var oldIndex = Effects.IndexOf(editor);
            if (oldIndex < 0) Effects.Insert(i, editor);
            else if (oldIndex != i) Effects.Move(oldIndex, i);
        }
        while (Effects.Count > next.Length) Effects.RemoveAt(Effects.Count - 1);
        for (var i = 0; i < next.Length; i++) next[i].Refresh(spec.Package.Effects[i]);
        base.Refresh(spec);
    }
}
