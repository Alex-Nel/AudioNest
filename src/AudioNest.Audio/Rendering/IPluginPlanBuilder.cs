using AudioNest.Domain;

namespace AudioNest.Audio;

/// <summary>Adapter for plans containing active native plugins. Owns its bake leases.</summary>
public interface IPluginPlanBuilder : IDisposable
{
    /// <summary>Share immutable bakes but isolate future additions and invalidations.</summary>
    IPluginPlanBuilder Fork(AudioStorage storage);
    RenderPlan Prepare(AudioProject project, Func<Guid, AudioBuffer> getBuffer, RenderPlan? previous = null,
        CancellationToken cancellationToken = default);
    Task<RenderPlan> PrepareAsync(AudioProject project, Func<Guid, AudioBuffer> getBuffer, RenderPlan? previous,
        CancellationToken cancellationToken);
}
