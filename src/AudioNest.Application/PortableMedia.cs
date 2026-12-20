using AudioNest.Audio;

namespace AudioNest.Application;

/// <summary>Recognize AudioNest's content-addressed originals without assuming legacy filenames are hashes.</summary>
public static class PortableMedia
{
    // Both a mixdown and a project save can replace a file. A saved media
    // copy may belong to a different project and be absent from this session.
    public static void CheckDestination(string path, IEnumerable<string> sources, CancellationToken token) =>
        ExportDestination.Check(path, sources, token, static file => ExpectedHash(file) is not null);

    public static string? ExpectedHash(string path)
    {
        if (Path.GetDirectoryName(path) is not { } directory ||
            !directory.EndsWith(".media", StringComparison.OrdinalIgnoreCase)) return null;

        var name = Path.GetFileNameWithoutExtension(path);
        return name.Length == 64 && name.All(char.IsAsciiHexDigit) ? name : null;
    }
}
