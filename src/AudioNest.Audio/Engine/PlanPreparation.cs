using AudioNest.Domain;

namespace AudioNest.Audio;

/// <summary>Builds detached graphs. Only the transport can install a graph for playback.</summary>
internal sealed class PlanPreparation(IAudioLibrary media, IPluginPlanBuilder? plugins)
{
    // Staged assets take precedence even when Open reuses IDs from the previous project.
    private Func<Guid, AudioBuffer> Resolver(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged)
    {
        var format = project.MixFormat();
        return id => staged is not null && staged.TryGetValue(id, out var buffer) ? buffer : media[id, format];
    }

    public bool NeedsWorker(AudioProject project, RenderPlan? previous, IReadOnlyDictionary<Guid, AudioBuffer>? staged) =>
        PreparationCost.NeedsWorker(project, previous, media.Storage.AssetLimit / ProjectPcm.BytesPerFrame,
            Resolver(project, staged));

    // Acquire either fork on the control thread before the previous plan can
    // retire. A cache kept solely for unmute needs no plugin worker.
    private (IPluginPlanBuilder? Cache, bool Bake) ForkPlugins(AudioProject project, TrackSelection selection,
        RenderPlan? previous, AudioPreparation mode)
    {
        if (plugins is null) return (null, false);
        foreach (var track in project.Tracks)
        {
            if (!selection.Includes(track)) continue;
            if (EffectPackages.RequiresBake(track.Effects) ||
                track.Clips.Any(c => !c.Muted && EffectPackages.RequiresBake(c.Effects)))
                return ((previous?.PluginCache ?? plugins).Fork(media.Storage, mode), true);
        }
        return (previous?.PluginCache?.ForkDeferred(project), false);
    }

    // Interactive edits resolve only the buffers the graph actually uses.
    public RenderPlan Build(AudioProject project, RenderPlan? previous, IReadOnlyDictionary<Guid, AudioBuffer>? staged,
        AudioPreparation mode = AudioPreparation.Edit)
    {
        var resolve = Resolver(project, staged);
        var (cache, bake) = ForkPlugins(project, new TrackSelection(project), previous, mode);

        try
        {
            var plan = bake ? cache!.Prepare(project, resolve, previous)
                : new RenderPlan(project, resolve, previous: previous);
            plan.PluginCache = cache;
            return plan;
        }
        catch
        {
            cache?.Dispose();
            throw;
        }
    }

    public async Task<RenderPlan> BuildAsync(AudioProject project, RenderPlan? previous,
        IReadOnlyDictionary<Guid, AudioBuffer>? staged, CancellationToken token, AudioPreparation mode)
    {
        // Resolve and pin on the control thread. Neither a worker nor an independent
        // export should consult the mutable library after a project replacement.
        var resolve = Resolver(project, staged);
        var selection = new TrackSelection(project);
        var sources = new Dictionary<Guid, AudioBuffer>();
        foreach (var track in project.Tracks)
        {
            if (!selection.Includes(track)) continue;
            foreach (var clip in track.Clips)
            {
                token.ThrowIfCancellationRequested();
                if (!clip.Muted && !sources.ContainsKey(clip.AssetId))
                    sources.Add(clip.AssetId, resolve(clip.AssetId));
            }
        }
        using var lease = AudioBuffer.Retain(sources.Values);
        AudioBuffer Snapshot(Guid id) => sources[id];

        // Also bypass the previous graph's built-in normalization measurements.
        if (mode == AudioPreparation.Reprocess) previous = null;
        var (cache, bake) = ForkPlugins(project, selection, previous, mode);

        // Plugin builders control thread affinity. A successful plan takes over
        // the fork's leases; a failed build must release them here.
        try
        {
            var plan = bake ? await cache!.PrepareAsync(project, Snapshot, previous, token)
                : await Task.Run(() => new RenderPlan(project, Snapshot, previous: previous, cancellationToken: token), token);
            plan.PluginCache = cache;
            return plan;
        }
        catch
        {
            cache?.Dispose();
            throw;
        }
    }
}
