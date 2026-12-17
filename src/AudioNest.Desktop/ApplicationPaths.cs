using AudioNest.Audio;

namespace AudioNest.Desktop;

/// <summary>One desktop data layout. Resolving paths never creates folders.</summary>
internal sealed class ApplicationPaths
{
    public static ApplicationPaths Default { get; } = new(Path.Combine(AudioStorage.DefaultRoot, "Media"));

    public string Media { get; }
    public string Settings { get; }
    public string Plugins { get; }
    public string EffectPackages { get; }
    public string Cache { get; }
    public string Decoded => Path.Combine(Cache, "Decoded");
    public string CacheLimit => Path.Combine(Settings, "audio-cache.limit");

    // A custom workspace names the media folder itself, not its parent.
    // Normalize trailing separators before deriving its siblings.
    public ApplicationPaths(string workspace)
    {
        Media = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        var root = Path.GetDirectoryName(Media) ?? Media;

        Settings = Path.Combine(root, "Settings");
        Plugins = Path.Combine(root, "Plugins");
        EffectPackages = Path.Combine(root, "EffectPackages");
        Cache = Path.Combine(root, "Cache");
    }
}
