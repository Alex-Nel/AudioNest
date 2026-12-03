using System.Collections.Immutable;

namespace AudioNest.Domain;

public sealed record EffectPackageDefinition(Guid Id, string Name, string Description, ImmutableArray<EffectSpec> Effects)
{
    public void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 120 ||
            Description is not { Length: <= 2000 })
            throw new InvalidDataException("Package needs a name (1–120 characters) and description of at most 2000 characters.");
        AudioProject.ValidateEffects(Effects, allowPackages: false);
    }
    public override string ToString() => Name;
}

// Saved is an embedded baseline, not a live link. Even a deleted library entry
// leaves the applied name, description, settings and reset configuration intact.
public sealed record AppliedEffectPackage(Guid InstanceId, EffectPackageDefinition Saved, ImmutableArray<EffectSpec> Effects);

public static class EffectPackages
{
    public static EffectSpec Apply(EffectPackageDefinition definition)
    {
        definition.Validate();
        return new EffectSpec(EffectKind.Package, 0, Package:
            new AppliedEffectPackage(Guid.NewGuid(), definition, Copy(definition.Effects)));
    }

    public static ImmutableArray<EffectSpec> Copy(ImmutableArray<EffectSpec> effects) =>
        effects.Select(e => e with { Plugin = e.Plugin is { } plugin ? plugin with { } : null }).ToImmutableArray();

    // Control-thread only. Live graphs contain the original leaf descriptions,
    // preserving state handoff and normalization prefix identity.
    public static IEnumerable<EffectSpec> Active(IEnumerable<EffectSpec> effects)
    {
        foreach (var effect in effects)
        {
            if (effect.Bypassed) continue;
            if (effect.Package is { } package)
            {
                foreach (var child in package.Effects)
                    if (!child.Bypassed) yield return child;
            }
            else yield return effect;
        }
    }

    public static ImmutableArray<EffectSpec> Ungroup(EffectSpec effect) =>
        effect.Package is { } package
            ? package.Effects.Select(e => effect.Bypassed ? e with { Bypassed = true } : e).ToImmutableArray()
            : [effect];

    public static ImmutableArray<EffectSpec> Flatten(IEnumerable<EffectSpec> effects) =>
        effects.SelectMany(e => Ungroup(e)).ToImmutableArray();

    public static string Name(EffectSpec effect) => effect.Package?.Saved.Name ?? effect.Plugin?.Name ?? BuiltInEffects.Name(effect.Kind);
}
