using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace AudioNest.Domain;

/// <summary>A non-destructive source region placed on the timeline; no samples are stored here.</summary>
public sealed record AudioClip
{
    // An optional constructor parameter preserves unity for absent JSON volume.
    // Source-generated init-only property setters otherwise supply default(float).
    [JsonConstructor]
    public AudioClip(float volume = 1) => Volume = volume;

    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid AssetId { get; init; }
    public string Name { get; init; } = "Audio clip";
    public bool Muted { get; init; }
    public bool Locked { get; init; }
    public float Volume { get; init; } = 1;
    public float Pan { get; init; }

    // Start is timeline time; SourceOffset is time within the referenced asset.
    // Trimming changes these bounds, never the source file.
    public long Start { get; init; }
    public long SourceOffset { get; init; }
    public long Length { get; init; }
    public ImmutableArray<EffectSpec> Effects { get; init; } = [];

    /// <summary>Exclusive timeline end frame, checked for overflow.</summary>
    [JsonIgnore]
    public long End => checked(Start + Length);
}
