using System.Collections.Immutable;

namespace AudioNest.Domain;

/// <summary>Portable library definition containing a flat ordered effect chain.</summary>
public sealed record EffectPackageDefinition(Guid Id, string Name, string Description, ImmutableArray<EffectSpec> Effects)
{
    /// <summary>Check display metadata and forbid nested packages in the saved chain.</summary>
    public void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 120 ||
            Description is not { Length: <= 2000 })
            throw new InvalidDataException("Package needs a name (1–120 characters) and description of at most 2000 characters.");

        AudioProject.ValidateEffects(Effects, allowPackages: false);
    }

    /// <summary>Show the package name in list controls.</summary>
    public override string ToString() => Name;
}

// Saved is an embedded baseline, not a live link. Even a deleted library entry
// leaves the applied name, description, settings and reset configuration intact.
public sealed record AppliedEffectPackage(Guid InstanceId, EffectPackageDefinition Saved, ImmutableArray<EffectSpec> Effects);

/// <summary>Pure transformations between saved, applied, and renderable effect chains.</summary>
public static class EffectPackages
{
    /// <summary>Create a separately identified applied instance from a valid library definition.</summary>
    public static EffectSpec Apply(EffectPackageDefinition definition)
    {
        definition.Validate();
        return new EffectSpec(EffectKind.Package, 0, Package:
            new AppliedEffectPackage(Guid.NewGuid(), definition, Copy(definition.Effects)));
    }

    /// <summary>Copy effect records and plugin state records for an independent applied chain.</summary>
    public static ImmutableArray<EffectSpec> Copy(ImmutableArray<EffectSpec> effects) =>
        effects.Select(e => e with { Plugin = e.Plugin is { } plugin ? plugin with { } : null }).ToImmutableArray();

    /// <summary>Native plugins and RNNoise require a prepared, latency-compensated chain.</summary>
    public static bool RequiresBake(ImmutableArray<EffectSpec> effects)
    {
        // Playback preparation checks every clip. Avoid allocating a flattened
        // enumerator for each ordinary built-in chain on every slider change.
        foreach (var effect in effects)
        {
            if (effect.Bypassed) continue;
            if (effect.Package is not null)
                return Active(effects).Any(e => e.Kind is EffectKind.Plugin or EffectKind.RNNoise);
            if (effect.Kind is EffectKind.Plugin or EffectKind.RNNoise) return true;
        }
        return false;
    }

    // Control-thread only. Live graphs contain the original leaf descriptions,
    // preserving state handoff and normalization prefix identity.
    /// <summary>Enumerate unbypassed leaf effects in processing order.</summary>
    public static IEnumerable<EffectSpec> Active(IEnumerable<EffectSpec> effects)
    {
        foreach (var effect in effects)
        {
            if (effect.Bypassed) continue;
            if (effect.Package is { } package)
            {
                // A wrapper's bypass skips its entire chain; otherwise honor each child bypass.
                foreach (var child in package.Effects)
                    if (!child.Bypassed) yield return child;
            }
            else yield return effect;
        }
    }

    /// <summary>Replace one wrapper by its children, propagating wrapper bypass if needed.</summary>
    public static ImmutableArray<EffectSpec> Ungroup(EffectSpec effect) =>
        effect.Package is { } package
            ? package.Effects.Select(e => effect.Bypassed ? e with { Bypassed = true } : e).ToImmutableArray()
            : [effect];

    /// <summary>Expand package wrappers into a flat, ordered chain of effects.</summary>
    public static ImmutableArray<EffectSpec> Flatten(IEnumerable<EffectSpec> effects) =>
        effects.SelectMany(e => Ungroup(e)).ToImmutableArray();

    /// <summary>Choose the display name for a package, plugin, or built-in effect.</summary>
    public static string Name(EffectSpec effect) => effect.Package?.Saved.Name ?? effect.Plugin?.Name ?? BuiltInEffects.Name(effect.Kind);
}
