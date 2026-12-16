using AudioNest.Audio;
using AudioNest.Hardware;
using AudioNest.Plugins;

namespace AudioNest.Desktop;

/// <summary>One editor engine and a factory for isolated drafts sharing the same plugin catalog and backend.</summary>
public sealed record DesktopAudio(IAudioEngine Engine, PluginRegistry Plugins, Func<IAudioEngine> CreateDraft)
{
    public static string DefaultWorkspace => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioNest", "Media");

    public static DesktopAudio Create(IAudioBackend backend, string? workspace = null, PluginRegistry? plugins = null,
        IPluginAudioRenderer? renderer = null, AudioLibrary? library = null, AudioTransport? transport = null)
    {
        var root = Path.GetDirectoryName(workspace ?? DefaultWorkspace)!;
        var registry = plugins ?? new PluginRegistry(Path.Combine(root, "Plugins"));
        var directory = Path.Combine(root, "Cache");
        var cache = library?.Storage.Cache ?? new AudioCache(Path.Combine(directory, "Decoded"),
            Path.Combine(root, "Settings", "audio-cache.limit"));
        AudioLibrary Media() => new(backend, new AudioStorage(directory, cache: cache));
        IPluginPlanBuilder Builder() => new PluginRenderCache(renderer ?? new PluginAudioRenderer(registry), registry);
        return new(new AudioEngine(backend, Builder(), library ?? Media(), transport), registry,
            () => new AudioEngine(backend, Builder(), Media()));
    }
}
