using AudioNest.Application;
using AudioNest.Hardware;

namespace AudioNest.Desktop;

public sealed partial class MainViewModel
{
    public AudioDeviceOptionsViewModel CreateAudioDeviceOptions() =>
        new(_engine.Devices, AudioDevices.Current, ApplyAudioDevices, () => CanEdit, AudioDevices.LoadError);

    /// <summary>Save app-level choices before releasing playback; no project/history edit is involved.</summary>
    public string? ApplyAudioDevices(AudioDeviceSettings settings)
    {
        if (!CanEdit) return "Stop recording or wait for the current operation before changing audio devices.";
        try
        {
            settings.Validate();
            static AudioDevice? Device(AudioDevicePreference? selection) =>
                selection is null ? null : new(selection.Id, selection.Name, false);
            _engine.Devices.ValidateSelection(Device(settings.Input), Device(settings.Output));
            AudioDevices.Save(settings); // Write failure leaves the running output untouched.
            var outputChanged = _engine.Devices.SetOutput(settings.Output?.Id, settings.MonoOutput);
            if (outputChanged) _outputPeak = 0;
            _status = outputChanged ? "Audio devices saved. Playback is paused; press Play to use the selected output." : "Audio devices saved.";
            Notify();
            return null;
        }
        catch (Exception ex) { ReportError(ex); return ex.Message; }
    }
}
