using System.Text.Json.Serialization;

namespace AudioNest.Domain;

public enum PluginTechnology { Vst2, Vst3 }

// No executable path in a project: only explicitly registered plugins can load.
// Immutable base64 snapshots keep applied instances and history independent.
public sealed record PluginSpec(PluginTechnology Technology, string ClassId, string Name, string Vendor, string State = "")
{
    [JsonIgnore]
    public string Key => $"{Technology}:{ClassId}";

    [JsonIgnore]
    public bool IsValid => Enum.IsDefined(Technology) && !string.IsNullOrWhiteSpace(ClassId) &&
        ClassId.Length <= 128 && !string.IsNullOrWhiteSpace(Name) && Name.Length <= 512 &&
        Vendor is { Length: <= 512 } && State is { Length: <= 8 * 1024 * 1024 } && ValidState(State);

    private static bool ValidState(string state) => System.Buffers.Text.Base64.IsValid(state);
}
