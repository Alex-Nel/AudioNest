using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>Persistence boundary for loading and saving project metadata.</summary>
public interface IProjectStore
{
    /// <summary>Read a project from the given path.</summary>
    Task<AudioProject> LoadAsync(string path, CancellationToken cancellationToken = default);
    /// <summary>Write a project to the given path.</summary>
    Task SaveAsync(AudioProject project, string path, CancellationToken cancellationToken = default);
}
