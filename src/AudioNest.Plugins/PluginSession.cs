using AudioNest.Domain;
using PluginUI.Host;
using PluginUI.Host.Catalog;

namespace AudioNest.Plugins;

/// <summary>Short-lived control-thread owner. Editors are disposed before this session.</summary>
public sealed class PluginSession : IDisposable
{
    private readonly PluginLoader _loader;
    public PluginSession(PluginRegistration registration, PluginSpec state)
    {
        if (!registration.Available) throw new InvalidOperationException(registration.Status);
        _loader = new PluginLoader(new PluginCatalog(), "AudioNest");
        try
        {
            // Restore a private native instance from the immutable project snapshot before processing.
            Instance = _loader.Load(registration.Description);
            if (!string.IsNullOrEmpty(state.State)) Instance.SetState(Convert.FromBase64String(state.State));
            if (Instance.IsInstrument || Instance.InputBuses.FirstOrDefault(b => !b.IsAuxiliary)?.ChannelCount is not (1 or 2) ||
                Instance.OutputBuses.FirstOrDefault(b => !b.IsAuxiliary)?.ChannelCount is not (1 or 2))
                throw new NotSupportedException("Only mono/stereo audio effects are supported.");
        }
        catch
        {
            _loader.Dispose();
            throw;
        }
    }

    public PluginInstance Instance { get; }
    public string CaptureState()
    {
        var state = Convert.ToBase64String(Instance.GetState());
        if (state.Length > 8 * 1024 * 1024) throw new InvalidDataException("Plugin state exceeds 8 MB.");
        return state;
    }
    public void Dispose() => _loader.Dispose();
}
