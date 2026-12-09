namespace AudioNest.Domain;

/// <summary>
/// Reference to source media normalized to the project clock.
/// Paths are absolute in a live session; persistence rebases them to portable relative paths.
/// Multiple clips can reference one asset without copying or changing the recording.
/// </summary>
public sealed record AudioAsset(Guid Id, string Path, long FrameCount);
