using System.Collections.Immutable;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Plugins;

namespace AudioNest.Desktop;

// Effect commands capture scope and immutable descriptions so stale editors cannot edit a new target.
public sealed partial class MainViewModel
{
    private void OnPackagesChanged() => Notify();

    /// <summary>Forward a package action only while its editor still targets the active chain.</summary>
    public void RequestPackageAction(PackageEffectEditorViewModel editor, PackageAction action)
    {
        if (editor.CanEdit) PackageActionRequested?.Invoke(editor, action);
    }

    /// <summary>Apply the current library definition to the focused effects target.</summary>
    public void AddPackage(EffectPackageDefinition definition)
    {
        if (!HasEffectTarget || FocusedTarget is not { } target) return;
        var current = Packages.Find(definition.Id);
        if (current is null) return;
        var applied = EffectPackages.Apply(current);
        Edit($"Add package {current.Name}", p => UpdateEffects(p, target, chain => chain.Add(applied)), keepPlaying: true);
    }

    /// <summary>Replace a package wrapper with its child effects if the editor is still current.</summary>
    public void UngroupPackage(PackageEffectEditorViewModel editor)
    {
        if (!editor.CanEdit) return;
        var expected = editor.Description;
        Edit("Ungroup effects", p => UpdateEffects(p, editor.Target, chain =>
            editor.Index >= chain.Length || !ReferenceEquals(chain[editor.Index], expected) ? chain :
            chain.RemoveAt(editor.Index).InsertRange(editor.Index, EffectPackages.Ungroup(expected))), keepPlaying: true);
    }

    // A draft has its own project/history/transport but deliberately shares plugin/package catalogs.
    public MainViewModel CreatePackageDraft(ImmutableArray<EffectSpec> effects)
    {
        AudioProject.ValidateEffects(effects, allowPackages: false);
        var session = new ProjectSession();
        var draft = new MainViewModel(session, new AudioLibrary(_backend), new AudioTransport(_backend),
            _backend, _store, _workspace, Plugins, packages: Packages);
        session.Open(new AudioProject { SampleRate = Project.SampleRate, Tracks = [new AudioTrack { Effects = EffectPackages.Copy(effects) }] });
        draft.Select(draft.Project.Tracks[0].Id, null);
        draft.Inspector.ShowProperties = false;
        return draft;
    }

    /// <summary>Prepare plugin-backed audio and retain a graph for safe live handoff.</summary>
    private RenderPlan PreparePlan(AudioProject project)
    {
        RefreshPluginAvailability();
        var next = _pluginAudio.Prepare(project, id => _library[id, new PcmFormat(project.SampleRate, 2)], _preparedPlan);
        _preparedPlan = next;
        _pluginPreparationFailed = false;
        return next;
    }

    /// <summary>Invalidate cached plugin renders when registry entries or availability change.</summary>
    private void RefreshPluginAvailability()
    {
        var stamp = $"{Plugins.Revision}:" + string.Join("|", Plugins.Entries.Select(e => $"{e.Key}:{e.Available}"));
        if (stamp == _pluginAvailability) return;
        _pluginAvailability = stamp;
        _pluginAudio.Clear();
    }

    /// <summary>Refresh the playing graph after plugin registry changes, pausing on failure.</summary>
    private void OnPluginsChanged()
    {
        try
        {
            _transport.UpdatePlan(PreparePlan(Project));
            Notify();
        }
        catch (Exception ex)
        {
            _transport.Pause();
            _pluginPreparationFailed = true;
            ReportError(ex);
        }
    }

    /// <summary>Capture a plugin's initial state and insert it into the focused chain.</summary>
    public void AddPlugin(PluginRegistration registration, Guid? packageId = null)
    {
        if (!HasEffectTarget || FocusedTarget is not { } target || !registration.Available) return;
        try
        {
            using var session = new PluginSession(registration, registration.Specification);
            var spec = registration.Specification with { State = session.CaptureState() };
            Edit($"Add {spec.Name}", p => UpdateEffects(p, target, chain => chain.Add(new EffectSpec(EffectKind.Plugin, 0, Plugin: spec)), packageId),
                keepPlaying: true);
        }
        catch (Exception ex) { ReportError(ex); }
    }

    public void RequestPluginEditor(PluginEffectEditorViewModel editor)
    {
        if (editor.CanOpen) PluginEditorRequested?.Invoke(editor);
    }

    /// <summary>Add a built-in effect directly to the selected clip.</summary>
    public void AddClipEffect(EffectKind kind)
    {
        if (SelectedClipId is not { } clip) return;
        var effect = BuiltInEffects.Create(kind);
        Edit("Add clip effect", p => ProjectEdits.UpdateClip(p, clip, c => c with { Effects = c.Effects.Add(effect) }), keepPlaying: true);
    }

    /// <summary>Add a built-in effect to the focused track, clip, or package.</summary>
    public void AddEffect(EffectKind kind, Guid? packageId = null)
    {
        if (!HasEffectTarget || FocusedTarget is not { } target) return;
        var effect = BuiltInEffects.Create(kind);
        Edit($"Add {BuiltInEffects.Name(kind)}", p => UpdateEffects(p, target, chain => chain.Add(effect), packageId), keepPlaying: true);
    }

    // Preserve record identity for no-ops; editor reconciliation and DSP state adoption rely on it.
    private static AudioProject UpdateEffects(AudioProject project, EffectTarget target, Func<ImmutableArray<EffectSpec>, ImmutableArray<EffectSpec>> change, Guid? packageId = null)
    {
        ImmutableArray<EffectSpec> Scoped(ImmutableArray<EffectSpec> chain)
        {
            // A package edit changes only its matching instance, not similarly named copies.
            if (packageId is null) return change(chain);
            for (var i = 0; i < chain.Length; i++)
                if (chain[i].Package is { } package && package.InstanceId == packageId)
                {
                    var next = change(package.Effects);
                    return next == package.Effects ? chain : chain.SetItem(i, chain[i] with { Package = package with { Effects = next } });
                }
            return chain;
        }

        return target.IsTrack ? ProjectEdits.UpdateTrack(project, target.Id, t =>
        {
            var next = Scoped(t.Effects);
            return next == t.Effects ? t : t with { Effects = next };
        }) : ProjectEdits.UpdateClip(project, target.Id, c =>
        {
            var next = Scoped(c.Effects);
            return next == c.Effects ? c : c with { Effects = next };
        });
    }

    /// <summary>Commit an editor change only if its captured effect still occupies that slot.</summary>
    public void ChangeEffect(EffectTarget target, int index, EffectSpec expected, EffectSpec? replacement, Guid? packageId = null)
    {
        if (!HasEffectTarget || FocusedTarget != target) return;
        Edit(replacement is null ? "Remove effect" : "Change effect", p => UpdateEffects(p, target, chain =>
            index < 0 || index >= chain.Length || !ReferenceEquals(chain[index], expected) || replacement == expected ? chain :
                replacement is null ? chain.RemoveAt(index) : chain.SetItem(index, replacement), packageId), keepPlaying: true);
    }

    /// <summary>Play a temporary effect change without adding a history entry.</summary>
    public void PreviewEffect(EffectTarget target, int index, EffectSpec expected, EffectSpec replacement, Guid? packageId = null)
    {
        if (!HasEffectTarget || FocusedTarget != target) return;
        var preview = UpdateEffects(Project, target, chain =>
            index < 0 || index >= chain.Length || !ReferenceEquals(chain[index], expected) ? chain : chain.SetItem(index, replacement), packageId);
        _transport.UpdatePlan(PreparePlan(preview));
    }

    /// <summary>Cancel pending slider edits before moving an effect inside its chain.</summary>
    public void ReorderEffect(EffectTarget target, int from, EffectSpec expected, int to, Guid? packageId = null)
    {
        if (!HasEffectTarget || FocusedTarget != target || from == to) return;
        foreach (var editor in Inspector.AllEditors) editor.CancelAdjustment();
        Edit("Reorder effects", p => UpdateEffects(p, target, chain =>
            from < 0 || from >= chain.Length || to < 0 || to >= chain.Length || !ReferenceEquals(chain[from], expected)
                ? chain : chain.RemoveAt(from).Insert(to, expected), packageId), keepPlaying: true);
    }

    /// <summary>Move an effect across package boundaries in one validated edit.</summary>
    public void MoveEffect(EffectTarget target, Guid? sourcePackage, int from, EffectSpec expected, Guid? destinationPackage, int insertion)
    {
        if (!HasEffectTarget || FocusedTarget != target) return;
        foreach (var editor in Inspector.AllEditors.ToArray()) editor.CancelAdjustment();
        Edit("Move effect", p => UpdateEffects(p, target,
            root => EffectChainMoves.Move(root, sourcePackage, from, expected, destinationPackage, insertion)), keepPlaying: true);
    }

    /// <summary>Commit a legacy clip editor change only while its effect identity matches.</summary>
    public void ChangeClipEffect(Guid clip, int index, EffectSpec expected, EffectSpec? replacement)
    {
        Edit(replacement is null ? "Remove clip effect" : "Change clip effect", p => ProjectEdits.UpdateClip(p, clip, c =>
            index < 0 || index >= c.Effects.Length || !ReferenceEquals(c.Effects[index], expected) || replacement == expected ? c
                : c with { Effects = replacement is null ? c.Effects.RemoveAt(index) : c.Effects.SetItem(index, replacement) }), keepPlaying: true);
    }

    /// <summary>Prepare temporary clip effect audio without changing session metadata.</summary>
    public void PreviewClipEffect(Guid clip, int index, EffectSpec expected, EffectSpec replacement)
    {
        if (!CanEdit) return;
        var preview = ProjectEdits.UpdateClip(Project, clip, c =>
            index < 0 || index >= c.Effects.Length || !ReferenceEquals(c.Effects[index], expected) ? c
                : c with { Effects = c.Effects.SetItem(index, replacement) });
        _transport.UpdatePlan(PreparePlan(preview));
    }

    // These compatibility commands edit ordered effects, unlike the independent volume fields.
    public void ApplyGain(float decibels, bool track)
    {
        // Keep other ordered effects while replacing the first gain with a compounded value.
        ImmutableArray<EffectSpec> Change(ImmutableArray<EffectSpec> effects)
        {
            var gain = effects.FirstOrDefault(e => e.Kind == EffectKind.Gain)?.Value ?? 1;
            return effects.RemoveAll(e => e.Kind == EffectKind.Gain)
                .Insert(0, new EffectSpec(EffectKind.Gain, Math.Clamp(gain * MathF.Pow(10, decibels / 20), 0, track ? 2 : 16)));
        }

        if (track && SelectedTrackId is { } tid)
            Edit("Track gain", p => ProjectEdits.UpdateTrack(p, tid, t => t with { Effects = Change(t.Effects) }), keepPlaying: true);
        else if (!track && SelectedClipId is { } cid)
            Edit("Clip gain", p => ProjectEdits.UpdateClip(p, cid, c => c with { Effects = Change(c.Effects) }));
    }

    /// <summary>Add or remove a hard limiter on the selected track or clip.</summary>
    public void ToggleLimiter(bool track)
    {
        static ImmutableArray<EffectSpec> Change(ImmutableArray<EffectSpec> effects) =>
            effects.Any(e => e.Kind == EffectKind.HardLimiter)
                ? effects.RemoveAll(e => e.Kind == EffectKind.HardLimiter)
                : effects.Add(new EffectSpec(EffectKind.HardLimiter, 0.9f));
        if (track && SelectedTrackId is { } tid)
            Edit("Toggle track hard limiter", p => ProjectEdits.UpdateTrack(p, tid, t => t with { Effects = Change(t.Effects) }), keepPlaying: true);
        else if (!track && SelectedClipId is { } cid)
            Edit("Toggle clip hard limiter", p => ProjectEdits.UpdateClip(p, cid, c => c with { Effects = Change(c.Effects) }));
    }
}
