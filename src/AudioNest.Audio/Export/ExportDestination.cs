namespace AudioNest.Audio;

/// <summary>Resolve path aliases on a worker, never on the device or UI thread.</summary>
public static class ExportDestination
{
    public const string ProtectedMediaMessage =
        "This file is project audio. Choose a different export filename to keep the original intact.";

    public static void Check(string destination, IEnumerable<string> sources, CancellationToken token,
        Func<string, bool>? reserved = null)
    {
        var target = Path.GetFullPath(destination);
        var directories = new Dictionary<string, string>(StringComparer.Ordinal);
        var resolvedTarget = ResolveFile(target);
        if (reserved is not null && (reserved(target) || reserved(resolvedTarget)))
            throw new IOException(ProtectedMediaMessage);

        // For a new output, lexical comparison is enough: there is no existing
        // file to alias. Avoid touching every source on slow or remote storage.
        var existing = File.Exists(target);
        foreach (var source in sources.Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(source);
            if (Same(path, target) || (existing && Same(ResolveFile(path), resolvedTarget)))
                throw new IOException(ProtectedMediaMessage);
        }

        // Resolve directory links as well as the last component: a junction can
        // otherwise expose the same source under an unrelated export folder.
        string ResolveFile(string path)
        {
            var file = new FileInfo(path);
            if (file.Exists && file.LinkTarget is not null)
                path = file.ResolveLinkTarget(true)!.FullName;

            return Path.Combine(ResolveDirectory(Path.GetDirectoryName(path)!), Path.GetFileName(path));
        }

        string ResolveDirectory(string path)
        {
            if (directories.TryGetValue(path, out var known)) return known;
            var directory = new DirectoryInfo(path);
            var parent = directory.Parent;
            if (parent is null) return path;
            var resolved = directory.Exists && directory.LinkTarget is not null
                ? directory.ResolveLinkTarget(true)!.FullName
                : Path.Combine(ResolveDirectory(parent.FullName), directory.Name);
            return directories[path] = resolved;
        }
    }

    // Be conservative on systems where a volume may be case-insensitive.
    private static bool Same(string left, string right) => string.Equals(left, right,
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
