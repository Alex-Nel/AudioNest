using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace AudioNest.Domain;

/// <summary>A track sums its clips, then applies its own volume, effects and balance.</summary>
public sealed record AudioTrack
{
    // Preserve unity when loading older projects that do not contain a volume field.
    [JsonConstructor]
    public AudioTrack(float volume = 1) => Volume = volume;

    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Audio track";
    public bool Muted { get; init; }
    public bool Solo { get; init; }
    public TrackChannelLayout Layout { get; init; } = TrackChannelLayout.Stereo;

    // Stereo balance: -1 is left, 0 preserves both channels, +1 is right.
    // Mono rendering ignores, rather than erases, this saved value.
    public float Pan { get; init; }
    public float Volume { get; init; } = 1;
    public ImmutableArray<EffectSpec> Effects { get; init; } = [];
    public ImmutableArray<AudioClip> Clips { get; init; } = [];
}

/// <summary>Stereo preserves channels; mono folds them for track rendering.</summary>
public enum TrackChannelLayout { Stereo, Mono }
