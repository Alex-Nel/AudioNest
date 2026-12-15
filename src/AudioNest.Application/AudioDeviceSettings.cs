namespace AudioNest.Application;

/// <summary>Backend-owned persistent identity and a display name for an unavailable device.</summary>
public sealed record AudioDevicePreference(string Id, string Name);

/// <summary>Application preferences, never project metadata. Null follows the OS default.</summary>
public sealed record AudioDeviceSettings(AudioDevicePreference? Input = null, AudioDevicePreference? Output = null,
    bool MonoInput = false, bool MonoOutput = false)
{
    public void Validate()
    {
        foreach (var device in new[] { Input, Output })
            if (device is not null && (string.IsNullOrWhiteSpace(device.Id) || device.Id.Length > 4096 ||
                string.IsNullOrWhiteSpace(device.Name) || device.Name.Length > 1024))
                throw new InvalidDataException("Invalid audio device preference.");
    }
}
