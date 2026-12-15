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
        var registry = plugins ?? new PluginRegistry(Path.Combine(Path.GetDirectoryName(workspace ?? DefaultWorkspace)!, "Plugins"));
        IPluginPlanBuilder Builder() => new PluginRenderCache(renderer ?? new PluginAudioRenderer(registry), registry);
        return new(new AudioEngine(backend, Builder(), library, transport), registry,
            () => new AudioEngine(backend, Builder()));
    }
}
