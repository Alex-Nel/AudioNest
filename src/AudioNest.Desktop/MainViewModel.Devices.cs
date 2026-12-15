using AudioNest.Application;
using AudioNest.Hardware;

namespace AudioNest.Desktop;

public sealed partial class MainViewModel
{
    public AudioDeviceOptionsViewModel CreateAudioDeviceOptions() =>
        new(_backend, AudioDevices.Current, ApplyAudioDevices, () => CanEdit, AudioDevices.LoadError);

    /// <summary>Save app-level choices before releasing playback; no project/history edit is involved.</summary>
    public string? ApplyAudioDevices(AudioDeviceSettings settings)
    {
        if (!CanEdit) return "Stop recording or wait for the current operation before changing audio devices.";
        try
        {
            settings.Validate();
            // Re-enumerate at Apply, not just at dialog creation. Never silently
            // redirect a missing or ambiguous saved input to a different microphone.
            static void Check(AudioDevicePreference? selected, IReadOnlyList<AudioDevice> devices)
            {
                if (selected is not null && devices.Count(d => d.Id == selected.Id) != 1)
                    throw new InvalidOperationException($"{selected.Name} is unavailable or ambiguous. Refresh or choose System default.");
            }
            if (settings.Input is not null) Check(settings.Input, _backend.GetInputDevices());
            if (settings.Output is not null) Check(settings.Output, _backend.GetOutputDevices());
            AudioDevices.Save(settings); // Write failure leaves the running output untouched.
            var outputChanged = _transport.SetOutputDevice(settings.Output?.Id, settings.MonoOutput);
            if (outputChanged) _outputPeak = 0;
            _status = outputChanged ? "Audio devices saved. Playback is paused; press Play to use the selected output." : "Audio devices saved.";
            Notify();
            return null;
        }
        catch (Exception ex) { ReportError(ex); return ex.Message; }
    }
}
