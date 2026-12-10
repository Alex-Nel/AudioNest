using System.Text.Json;
using System.Text.Json.Serialization;
using AudioNest.Application;

namespace AudioNest.Persistence;

public sealed record AudioDeviceSettingsDocument(int Version, AudioDeviceSettings Devices);

/// <summary>Local application settings with atomic publication, independent of project/history.</summary>
public sealed class AudioDeviceSettingsStore
{
    private readonly string _path;
    public AudioDeviceSettings Current { get; private set; } = new();
    public string? LoadError { get; }

    public AudioDeviceSettingsStore(string directory)
    {
        _path = Path.Combine(directory, "audio-devices.json");
        try
        {
            if (!File.Exists(_path)) return;
            if (new FileInfo(_path).Length > 64 * 1024) throw new InvalidDataException("Audio settings file is too large.");
            var document = JsonSerializer.Deserialize(File.ReadAllText(_path), AudioDeviceSettingsJson.Default.AudioDeviceSettingsDocument);
            if (document is not { Version: 1, Devices: not null }) throw new InvalidDataException("Unsupported audio settings file.");
            document.Devices.Validate();
            Current = document.Devices;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { LoadError = $"Cannot read audio device settings: {ex.Message}"; }
    }

    public void Save(AudioDeviceSettings settings)
    {
        if (LoadError is not null) throw new InvalidDataException(LoadError);
        settings.Validate();
        if (settings == Current) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, new AudioDeviceSettingsDocument(1, settings),
                    AudioDeviceSettingsJson.Default.AudioDeviceSettingsDocument);
                stream.Flush(true);
            }
            File.Move(temp, _path, true);
            Current = settings;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AudioDeviceSettingsDocument))]
internal partial class AudioDeviceSettingsJson : JsonSerializerContext;
