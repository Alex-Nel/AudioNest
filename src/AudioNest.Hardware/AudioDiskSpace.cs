namespace AudioNest.Hardware;

/// <summary>Best-effort preflight. Quotas and concurrent writers still require handling write failures.</summary>
public static class AudioDiskSpace
{
    public const long Reserve = 32L << 20;

    public static void Require(string directory, long bytes, string purpose)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        var path = Path.GetFullPath(directory);
        long available;
        try
        {
            if (OperatingSystem.IsWindows() && path.StartsWith(@"\\", StringComparison.Ordinal)) return;
            available = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(path)! : path).AvailableFreeSpace;
        }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        if (available - Reserve < bytes)
            throw new IOException($"Not enough space in {directory} for {purpose}. Free disk space and retry.");
    }
}
