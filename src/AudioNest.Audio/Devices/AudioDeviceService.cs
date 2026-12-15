using AudioNest.Hardware;

namespace AudioNest.Audio;

public interface IAudioDeviceService : IAudioDeviceProvider
{
    void ValidateSelection(AudioDevice? input, AudioDevice? output);
    bool SetOutput(string? id, bool mono);
}

internal sealed class AudioDeviceService(IAudioDeviceProvider provider, AudioTransport transport) : IAudioDeviceService
{
    public IReadOnlyList<AudioDevice> GetInputDevices()
    {
        transport.Lifetime.EnsureOpen();
        return provider.GetInputDevices();
    }
    public IReadOnlyList<AudioDevice> GetOutputDevices()
    {
        transport.Lifetime.EnsureOpen();
        return provider.GetOutputDevices();
    }

    // Revalidate at Apply. Missing or ambiguous explicit devices must never silently use the default.
    public void ValidateSelection(AudioDevice? input, AudioDevice? output)
    {
        transport.Lifetime.EnsureIdle();
        static void Check(AudioDevice selected, IReadOnlyList<AudioDevice> devices)
        {
            if (devices.Count(d => d.Id == selected.Id) != 1)
                throw new InvalidOperationException($"{selected.Name} is unavailable or ambiguous. Refresh or choose System default.");
        }
        if (input is not null) Check(input, GetInputDevices());
        if (output is not null) Check(output, GetOutputDevices());
    }

    public bool SetOutput(string? id, bool mono) => transport.SetOutputDevice(id, mono);
}
