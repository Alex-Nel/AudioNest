using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace AudioNest.Domain;

/// <summary>
/// Immutable project metadata shared by editing, persistence and rendering.
/// Times are integer sample frames in the project clock, never UI pixels or wall time.
/// Audio samples and native handles belong to services, not these records.
/// </summary>
public sealed record AudioProject
{
    public const int CurrentVersion = 8;
    public int Version { get; init; } = CurrentVersion;
    public string Name { get; init; } = "Untitled";
    public int SampleRate { get; init; } = 48000;
    public ImmutableArray<AudioAsset> Assets { get; init; } = [];
    public ImmutableArray<AudioTrack> Tracks { get; init; } = [];

    /// <summary>End frame of the last clip, or zero when the project has no clips.</summary>
    [JsonIgnore]
    public long Duration
    {
        get
        {
            long end = 0;
            foreach (var track in Tracks)
                foreach (var clip in track.Clips) end = Math.Max(end, clip.End);
            return end;
        }
    }

    /// <summary>Reject malformed project metadata before it enters history, persistence, or rendering.</summary>
    public void Validate()
    {
        // Check the schema and project clock before inspecting nested collections.
        if (Version != CurrentVersion)
            throw new InvalidDataException($"Unsupported project version {Version}.");

        if (string.IsNullOrWhiteSpace(Name) || SampleRate is < 8000 or > 192000 ||
            Assets.IsDefault || Tracks.IsDefault)
            throw new InvalidDataException("Invalid project header.");

        // Identity is unique across assets, tracks and clips, not just within each collection.
        var ids = new HashSet<Guid>();
        var assets = new Dictionary<Guid, AudioAsset>(Assets.Length);
        foreach (var asset in Assets)
        {
            if (asset is null || asset.Id == Guid.Empty || !ids.Add(asset.Id) || string.IsNullOrWhiteSpace(asset.Path) ||
                asset.FrameCount <= 0)
                throw new InvalidDataException("Invalid or duplicate audio asset.");
            assets.Add(asset.Id, asset);
        }

        foreach (var track in Tracks)
        {
            // Validate track-level mix and effects even when the track contains no clips.
            if (track is null || track.Id == Guid.Empty || !ids.Add(track.Id) || string.IsNullOrWhiteSpace(track.Name) ||
                track.Clips.IsDefault || !float.IsFinite(track.Pan) || track.Pan is < -1 or > 1 ||
                !Enum.IsDefined(track.Layout) || !float.IsFinite(track.Volume) || track.Volume is < 0 or > 16)
                throw new InvalidDataException("Invalid or duplicate track.");

            ValidateEffects(track.Effects);

            foreach (var clip in track.Clips)
            {
                if (clip is null) throw new InvalidDataException("Null clip.");
                // Each clip must refer to a known asset and fit within both source and timeline bounds.
                assets.TryGetValue(clip.AssetId, out var asset);
                // Subtract before comparing source bounds to avoid overflowing long values.
                if (clip.Id == Guid.Empty || !ids.Add(clip.Id) || asset is null ||
                    string.IsNullOrWhiteSpace(clip.Name) || clip.Start < 0 || clip.SourceOffset < 0 ||
                    clip.Length <= 0 || clip.Length > long.MaxValue - clip.Start ||
                    clip.SourceOffset > asset.FrameCount || clip.Length > asset.FrameCount - clip.SourceOffset ||
                    !float.IsFinite(clip.Volume) || clip.Volume is < 0 or > 2 ||
                    !float.IsFinite(clip.Pan) || clip.Pan is < -1 or > 1)
                    throw new InvalidDataException("Invalid clip bounds or missing asset reference.");

                ValidateEffects(clip.Effects);
            }
        }
    }

    /// <summary>Validate an ordered effect chain, including any non-nested package children.</summary>
    public static void ValidateEffects(ImmutableArray<EffectSpec> effects, bool allowPackages = true)
    {
        if (effects.IsDefault || effects.Length > 1024) throw new InvalidDataException("Missing or oversized effect chain.");
        if (effects.IsEmpty) return;

        var packages = new HashSet<Guid>();
        foreach (var effect in effects)
        {
            // Packages carry a saved baseline and editable children; nested packages are forbidden.
            if (effect?.Kind == EffectKind.Package)
            {
                if (!allowPackages || effect.Package is not { } package || package.InstanceId == Guid.Empty ||
                    !packages.Add(package.InstanceId) || effect.Plugin is not null)
                    throw new InvalidDataException("Invalid, duplicate, or nested effect package.");

                if (package.Saved is null) throw new InvalidDataException("Missing saved package configuration.");
                package.Saved.Validate();

                // Child chains use the same parameter checks, but cannot contain another wrapper.
                ValidateEffects(package.Effects, allowPackages: false);
                continue;
            }

            // Check every persisted field, even when the current effect kind does not use it.
            // This keeps malformed settings out of history, JSON and processor construction.
            if (effect is null || !float.IsFinite(effect.Value) ||
                effect.Package is not null ||
                !float.IsFinite(effect.Ratio) || effect.Ratio is < 1 or > 20 ||
                !float.IsFinite(effect.AttackMs) || effect.AttackMs is < 0.1f or > 200 ||
                !float.IsFinite(effect.ReleaseMs) || effect.ReleaseMs is < 1 or > 2000 ||
                !float.IsFinite(effect.MakeupDb) || effect.MakeupDb is < 0 or > 24 ||
                !float.IsFinite(effect.ReductionDb) || effect.ReductionDb is < 0 or > 36 ||
                !float.IsFinite(effect.Mix) || effect.Mix is < 0 or > 1 ||
                !float.IsFinite(effect.Feedback) || effect.Feedback is < 0 or > 0.9f ||
                !float.IsFinite(effect.Damping) || effect.Damping is < 0 or > 0.95f ||
                !float.IsFinite(effect.OutputDb) || effect.OutputDb is < -36 or > 0 || effect.Kind switch
                {
                    // Value uses different units and limits for each effect; an unknown
                    // kind (or invalid plugin identity) is never accepted by default.
                    EffectKind.Gain => effect.Value is < 0 or > 16,
                    EffectKind.HardLimiter or EffectKind.Limiter or EffectKind.Normalizer => effect.Value is <= 0 or > 1,
                    EffectKind.Compressor => effect.Value is < -60 or > 0,
                    EffectKind.NoiseReduction or EffectKind.RNNoise => effect.Value is < -90 or > -10,
                    EffectKind.Amplifier => effect.Value is < -60 or > 36,
                    EffectKind.Reverb => effect.Value is < 0.2f or > 10,
                    EffectKind.Echo => effect.Value is < 10 or > 2000,
                    EffectKind.Distortion => effect.Value is < 0 or > 36,
                    EffectKind.Plugin => effect.Plugin is null || !effect.Plugin.IsValid,
                    _ => true
                })
                throw new InvalidDataException("Unsupported effect or invalid effect parameter.");
        }
    }
}
