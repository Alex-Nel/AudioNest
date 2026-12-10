using AudioNest.Domain;

namespace AudioNest.Desktop;

/// <summary>A native editor works on a snapshot; Apply commits only if this effect is still current.</summary>
public sealed class PluginEffectEditorViewModel : ClipEffectEditorViewModel
{
    public PluginEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, clip, index, spec, isTrack)
    {
        OpenInterface = new(() => Owner.RequestPluginEditor(this), () => CanOpen);
    }

    public override string Name => Spec.Plugin!.Name;
    public PluginSpec Plugin => Spec.Plugin!;
    public bool CanOpen => CanEdit && Owner.Plugins.Find(Plugin)?.Available == true;
    public string PluginStatus => Owner.Plugins.Find(Plugin)?.Available == true
        ? $"{Plugin.Technology} · Settings take effect when you Apply."
        : $"{Owner.Plugins.Status(Plugin)}. Audio passes through; saved settings are retained.";
    public UiCommand OpenInterface { get; }

    public override void Refresh(EffectSpec spec)
    {
        base.Refresh(spec);
        OpenInterface.Refresh();
    }

    /// <summary>Commit plugin state only if the same effect is still selected.</summary>
    public void ApplyState(EffectSpec expected, string state)
    {
        if (CanEdit && ReferenceEquals(Spec, expected) && state != Plugin.State)
            Commit(Spec with { Plugin = Plugin with { State = state } });
    }
}
