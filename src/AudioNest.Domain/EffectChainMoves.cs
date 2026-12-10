using System.Collections.Immutable;

namespace AudioNest.Domain;

/// <summary>Atomic moves between the root chain and its non-nested packages.</summary>
public static class EffectChainMoves
{
    // insertion is a boundary in the destination BEFORE removing the source.
    /// <summary>Move a specific effect between root and package chains without mutating the input.</summary>
    public static ImmutableArray<EffectSpec> Move(ImmutableArray<EffectSpec> root, Guid? sourcePackage, int sourceIndex, EffectSpec expected, Guid? destinationPackage, int insertion)
    {
        var source = Find(root, sourcePackage);
        var destination = Find(root, destinationPackage);

        // Missing containers, stale editor identities, out-of-range boundaries, and
        // attempts to nest a package all leave the original chain untouched.
        if (source.IsDefault || destination.IsDefault || sourceIndex < 0 || sourceIndex >= source.Length ||
            !ReferenceEquals(source[sourceIndex], expected) || insertion < 0 || insertion > destination.Length ||
            expected.Kind == EffectKind.Package && destinationPackage is not null) return root;

        if (sourcePackage == destinationPackage)
        {
            // Removing the source shifts all later insertion boundaries left by one slot.
            var index = insertion > sourceIndex ? insertion - 1 : insertion;
            return index == sourceIndex ? root : Replace(root, sourcePackage, source.RemoveAt(sourceIndex).Insert(index, expected));
        }

        // Resolve the destination again after removal because an immutable root or
        // package wrapper may have been replaced by the first operation.
        var removed = Replace(root, sourcePackage, source.RemoveAt(sourceIndex));
        return Replace(removed, destinationPackage, Find(removed, destinationPackage).Insert(insertion, expected));
    }

    /// <summary>Find either the root chain or the child chain with a given instance ID.</summary>
    private static ImmutableArray<EffectSpec> Find(ImmutableArray<EffectSpec> root, Guid? package) =>
        package is null ? root : root.FirstOrDefault(e => e.Package?.InstanceId == package)?.Package?.Effects ?? default;

    /// <summary>Replace one immutable chain in the root or its matching package wrapper.</summary>
    private static ImmutableArray<EffectSpec> Replace(ImmutableArray<EffectSpec> root, Guid? package, ImmutableArray<EffectSpec> children)
    {
        if (package is null) return children;
        for (var i = 0; i < root.Length; i++)
            if (root[i].Package is { } group && group.InstanceId == package)
                return root.SetItem(i, root[i] with { Package = group with { Effects = children } });
                
        return root;
    }
}
