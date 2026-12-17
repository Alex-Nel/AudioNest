namespace AudioNest.Application;

/// <summary>Recognize AudioNest's content-addressed originals without assuming legacy filenames are hashes.</summary>
public static class PortableMedia
{
    public static string? ExpectedHash(string path)
    {
        if (Path.GetDirectoryName(path) is not { } directory ||
            !directory.EndsWith(".media", StringComparison.OrdinalIgnoreCase)) return null;

        var name = Path.GetFileNameWithoutExtension(path);
        return name.Length == 64 && name.All(char.IsAsciiHexDigit) ? name : null;
    }
}
