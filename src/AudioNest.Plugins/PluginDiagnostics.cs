namespace AudioNest.Plugins;

/// <summary>Consistent user guidance for scanner failures, retaining the underlying technical detail.</summary>
public static class PluginDiagnostics
{
    private const string DetailMarker = "Scanner detail: ";
    private const string LoadHelp =
        "Unable to load this plugin. Check that it is a standalone VST effect compatible with " +
        "AudioNest's platform and architecture. Some plugins require their original host.";

    /// <summary>Format a scan error without duplicating guidance already stored in older registrations.</summary>
    public static string Failure(string? error)
    {
        // Older registrations may contain presentation guidance as well as the
        // native error. Keep only the technical detail when formatting it again.
        var marker = error?.LastIndexOf(DetailMarker, StringComparison.Ordinal) ?? -1;
        var detail = marker < 0 ? error : error![(marker + DetailMarker.Length)..];

        return string.IsNullOrWhiteSpace(detail) ? LoadHelp : $"{LoadHelp}\n{DetailMarker}{detail}";
    }
}
