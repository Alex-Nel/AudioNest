using AudioNest.Domain;

namespace AudioNest.Audio;

/// <summary>Control-thread adapter for plans containing active native plugins.</summary>
public interface IPluginPlanBuilder
{
    /// <summary>Share immutable bakes but isolate future additions and invalidations.</summary>
    IPluginPlanBuilder Fork();
    RenderPlan Prepare(AudioProject project, Func<Guid, AudioBuffer> getBuffer, RenderPlan? previous = null,
        CancellationToken cancellationToken = default);
}
