using AudioNest.Domain;

namespace AudioNest.Audio;

/// <summary>Adapter for plans containing active native plugins. Owns its bake leases.</summary>
public interface IPluginPlanBuilder : IDisposable
{
    /// <summary>Check catalog availability once per prediction, before inspecting individual inputs.</summary>
    bool HasCurrentBakes => false;
    bool CanReuse(AudioTrack track, AudioClip? clip, int rate, long duration, Func<Guid, AudioBuffer> resolve) => false;
    /// <summary>Share immutable bakes but isolate future additions and invalidations.</summary>
    IPluginPlanBuilder Fork(AudioStorage storage, AudioPreparation mode = AudioPreparation.Edit);
    /// <summary>Retain existing results for excluded inputs without scheduling any plugin work.</summary>
    IPluginPlanBuilder? ForkDeferred(AudioProject project) => null;
    RenderPlan Prepare(AudioProject project, Func<Guid, AudioBuffer> getBuffer, RenderPlan? previous = null,
        CancellationToken cancellationToken = default);
    Task<RenderPlan> PrepareAsync(AudioProject project, Func<Guid, AudioBuffer> getBuffer, RenderPlan? previous,
        CancellationToken cancellationToken);
}
