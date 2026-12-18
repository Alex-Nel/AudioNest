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

    private IPluginPlanBuilder? ForkPlugins(AudioProject project, RenderPlan? previous, AudioPreparation mode)
    {
        if (plugins is null || !project.Tracks.Any(t => EffectPackages.RequiresBake(t.Effects) ||
            t.Clips.Any(c => EffectPackages.RequiresBake(c.Effects)))) return null;

        return (previous?.PluginCache ?? plugins).Fork(media.Storage, mode);
    }

    // Interactive edits resolve only the buffers the graph actually uses.
    public RenderPlan Build(AudioProject project, RenderPlan? previous, IReadOnlyDictionary<Guid, AudioBuffer>? staged,
        AudioPreparation mode = AudioPreparation.Edit)
    {
        var resolve = Resolver(project, staged);
        var cache = ForkPlugins(project, previous, mode);
        if (cache is null) return new RenderPlan(project, resolve, previous: previous);

        try
        {
            var plan = cache.Prepare(project, resolve, previous);
            plan.PluginCache = cache;
            return plan;
        }
        catch
        {
            cache.Dispose();
            throw;
        }
    }

    public async Task<RenderPlan> BuildAsync(AudioProject project, RenderPlan? previous,
        IReadOnlyDictionary<Guid, AudioBuffer>? staged, CancellationToken token, AudioPreparation mode)
    {
        // Resolve and pin on the control thread. Neither a worker nor an independent
        // export should consult the mutable library after a project replacement.
        var resolve = Resolver(project, staged);
        var sources = project.Assets.ToDictionary(a => a.Id, a => resolve(a.Id));
        using var lease = AudioBuffer.Retain(sources.Values);
        AudioBuffer Snapshot(Guid id) => sources[id];

        // Also bypass the previous graph's built-in normalization measurements.
        if (mode == AudioPreparation.Reprocess) previous = null;
        var cache = ForkPlugins(project, previous, mode);
        if (cache is null)
            return await Task.Run(() => new RenderPlan(project, Snapshot, previous: previous, cancellationToken: token), token);

        // Plugin builders control thread affinity. A successful plan takes over
        // the fork's leases; a failed build must release them here.
        try
        {
            var plan = await cache.PrepareAsync(project, Snapshot, previous, token);
            plan.PluginCache = cache;
            return plan;
        }
        catch
        {
            cache.Dispose();
            throw;
        }
    }
}
