using AudioNest.Audio;
using AudioNest.Hardware;
using AudioNest.Plugins;

namespace AudioNest.Desktop;

/// <summary>One editor engine and a factory for isolated drafts sharing the same plugin catalog and backend.</summary>
public sealed record DesktopAudio(IAudioEngine Engine, PluginRegistry Plugins, Func<IAudioEngine> CreateDraft)
{
    public static string DefaultWorkspace => ApplicationPaths.Default.Media;

    internal ApplicationPaths Paths { get; init; } = ApplicationPaths.Default;

    internal DesktopAudio Draft() => this with { Engine = CreateDraft() };

    public static DesktopAudio Create(IAudioBackend backend, string? workspace = null, PluginRegistry? plugins = null,
        IPluginAudioRenderer? renderer = null, AudioLibrary? library = null, AudioTransport? transport = null)
    {
        var paths = workspace is null ? ApplicationPaths.Default : new ApplicationPaths(workspace);
        var registry = plugins ?? new PluginRegistry(paths.Plugins);
        var cache = library?.Storage.Cache ?? new AudioCache(paths.Decoded, paths.CacheLimit);

        // Drafts share persistent files but own separate RAM budgets and playback graphs.
        AudioLibrary Media() => new(backend, new AudioStorage(paths.Cache, cache: cache));
        IPluginPlanBuilder Builder() => new PluginRenderCache(renderer ?? new PluginAudioRenderer(registry), registry);

        return new(new AudioEngine(backend, Builder(), library ?? Media(), transport), registry,
            () => new AudioEngine(backend, Builder(), Media()))
        { Paths = paths };
    }
}
