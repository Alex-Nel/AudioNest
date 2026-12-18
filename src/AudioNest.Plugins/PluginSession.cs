using AudioNest.Domain;
using PluginUI.Host;
using PluginUI.Host.Catalog;
using PluginUI.Host.Vst3;

namespace AudioNest.Plugins;

/// <summary>Short-lived control-thread owner. Editors are disposed before this session.</summary>
public sealed class PluginSession : IDisposable
{
    private readonly IDisposable _owner;
    private bool _editing;

    /// <summary>Keep a UI-owned instance exclusive without waiting on the UI thread.</summary>
    public static PluginSession OpenForEditing(PluginRegistration registration, PluginSpec state)
    {
        NativeBakeBatch.EnterEditor();
        try { return new PluginSession(registration, state) { _editing = true }; }
        catch { NativeBakeBatch.Exit(); throw; }
    }

    /// <summary>Load a registered effect into a private native instance and restore its saved state.</summary>
    public PluginSession(PluginRegistration registration, PluginSpec state) : this(registration, state, null) { }

    // In a parallel batch only the VST3 factory is shared. The worker owns
    // its instance until disposal; the batch outlives every such instance.
    internal PluginSession(PluginRegistration registration, PluginSpec state, Vst3Module? module)
    {
        if (!registration.Available) throw new InvalidOperationException(registration.Status);

        if (module is not null)
        {
            Instance = module.CreatePlugin(Vst3Identifiers.FromFuidString(registration.Description.ClassId));
            _owner = Instance;
        }
        else
        {
            var loader = new PluginLoader(new PluginCatalog(), "AudioNest");
            _owner = loader;
            try { Instance = loader.Load(registration.Description); }
            catch { loader.Dispose(); throw; }
        }
        try
        {
            // Restore a private native instance from the immutable project snapshot before processing.
            if (!string.IsNullOrEmpty(state.State)) Instance.SetState(Convert.FromBase64String(state.State));

            // Check the actual instance's main buses rather than relying solely on scan metadata.
            if (Instance.IsInstrument || Instance.InputBuses.FirstOrDefault(b => !b.IsAuxiliary)?.ChannelCount is not (1 or 2) ||
                Instance.OutputBuses.FirstOrDefault(b => !b.IsAuxiliary)?.ChannelCount is not (1 or 2))
                throw new NotSupportedException("Only mono/stereo audio effects are supported.");
        }
        // A failed restore or layout check must also release the partially loaded native instance.
        catch
        {
            _owner.Dispose();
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
    public void Dispose()
    {
        try { _owner.Dispose(); }
        finally
        {
            if (_editing)
            {
                _editing = false;
                NativeBakeBatch.Exit();
            }
        }
    }
}
