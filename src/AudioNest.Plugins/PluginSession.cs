using AudioNest.Domain;
using PluginUI.Host;
using PluginUI.Host.Catalog;

namespace AudioNest.Plugins;

/// <summary>Short-lived control-thread owner. Editors are disposed before this session.</summary>
public sealed class PluginSession : IDisposable
{
    private readonly PluginLoader _loader;

    /// <summary>Load a registered effect into a private native instance and restore its saved state.</summary>
    public PluginSession(PluginRegistration registration, PluginSpec state)
    {
        if (!registration.Available) throw new InvalidOperationException(registration.Status);

        _loader = new PluginLoader(new PluginCatalog(), "AudioNest");
        try
        {
            // Restore a private native instance from the immutable project snapshot before processing.
            Instance = _loader.Load(registration.Description);
            if (!string.IsNullOrEmpty(state.State)) Instance.SetState(Convert.FromBase64String(state.State));

            // Check the actual instance's main buses rather than relying solely on scan metadata.
            if (Instance.IsInstrument || Instance.InputBuses.FirstOrDefault(b => !b.IsAuxiliary)?.ChannelCount is not (1 or 2) ||
                Instance.OutputBuses.FirstOrDefault(b => !b.IsAuxiliary)?.ChannelCount is not (1 or 2))
                throw new NotSupportedException("Only mono/stereo audio effects are supported.");
        }
        // A failed restore or layout check must also release the partially loaded native instance.
        catch
        {
            _loader.Dispose();
            throw;
        }
    }

    public PluginInstance Instance { get; }

    /// <summary>Capture bounded, base64-encoded state for an immutable project snapshot.</summary>
    public string CaptureState()
    {
        var state = Convert.ToBase64String(Instance.GetState());
        if (state.Length > 8 * 1024 * 1024) throw new InvalidDataException("Plugin state exceeds 8 MB.");
        return state;
    }

    /// <summary>Release the loader and the native instance it owns.</summary>
    public void Dispose() => _loader.Dispose();
}
