using System.Collections.ObjectModel;
using AudioNest.Domain;
using AudioNest.Plugins;

namespace AudioNest.Desktop;

/// <summary>Actions that may require a confirmation or library decision.</summary>
public enum PackageAction { Reset, SaveAsNew, UpdateSaved, Ungroup, Remove }

/// <summary>Editor for a package wrapper and its ordered child effects.</summary>
public sealed class PackageEffectEditorViewModel : ClipEffectEditorViewModel
{
    public PackageEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false) : base(owner, clip, index, spec, isTrack) { }
    public AppliedEffectPackage Package => Spec.Package!;
    public override string Name => Package.Saved.Name;
    public string DescriptionText => Package.Saved.Description;
    public ObservableCollection<ClipEffectEditorViewModel> Effects { get; } = [];
    public bool HasChildren => Effects.Count > 0;
    public EffectPackageDefinition SavedDefinition => Owner.Packages.Find(Package.Saved.Id) ?? Package.Saved;
    public bool IsModified => !Package.Effects.AsSpan().SequenceEqual(SavedDefinition.Effects.AsSpan());
    public string Summary => $"{Package.Effects.Length} {(Package.Effects.Length == 1 ? "effect" : "effects")}{(IsModified ? " · Modified" : "")}";
    public bool HasLibraryEntry => Owner.Packages.Find(Package.Saved.Id) is not null;
    public void AddEffect(EffectKind kind) { if (CanEdit) Owner.AddEffect(kind, Package.InstanceId); }
    public void AddPlugin(PluginRegistration plugin) { if (CanEdit) Owner.AddPlugin(plugin, Package.InstanceId); }
    public void Request(PackageAction action) => Owner.RequestPackageAction(this, action);

    /// <summary>Replace this applied copy's children with the current saved definition.</summary>
    public void ResetToSaved()
    {
        if (!CanEdit) return;
        var saved = SavedDefinition;
        Commit(Spec with { Package = Package with { Saved = saved, Effects = EffectPackages.Copy(saved.Effects) } });
    }
    
    public void Ungroup() => Owner.UngroupPackage(this);
    
    /// <summary>Cancel child previews before clearing the wrapper's preview.</summary>
    public override void CancelAdjustment()
    {
        foreach (var editor in Effects) editor.CancelAdjustment();
        base.CancelAdjustment();
    }
}
