using System.Text.Json.Serialization;

namespace AudioNest.Domain;

/// <summary>Native plugin formats that can be referenced by a project.</summary>
public enum PluginTechnology { Vst2, Vst3 }

// No executable path in a project: only explicitly registered plugins can load.
// Immutable base64 snapshots keep applied instances and history independent.
public sealed record PluginSpec(PluginTechnology Technology, string ClassId, string Name, string Vendor, string State = "")
{
    /// <summary>Stable format-and-class identity, independent of the installed file path.</summary>
    [JsonIgnore]
    public string Key => $"{Technology}:{ClassId}";

    /// <summary>Check persisted identity fields and bound the encoded state snapshot.</summary>
    [JsonIgnore]
    public bool IsValid => Enum.IsDefined(Technology) && !string.IsNullOrWhiteSpace(ClassId) &&
        ClassId.Length <= 128 && !string.IsNullOrWhiteSpace(Name) && Name.Length <= 512 &&
        Vendor is { Length: <= 512 } && State is { Length: <= 8 * 1024 * 1024 } && ValidState(State);

    /// <summary>Reject malformed base64 before handing plugin state to a native host.</summary>
    private static bool ValidState(string state) => System.Buffers.Text.Base64.IsValid(state);
}
