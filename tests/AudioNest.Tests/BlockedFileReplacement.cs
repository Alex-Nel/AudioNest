namespace AudioNest.Tests;

/// <summary>Force atomic replacement to fail on every OS, without relying on file-share locks.</summary>
internal sealed class BlockedFileReplacement : IDisposable
{
    private readonly string _path;
    private readonly string _backup;
    private readonly string _marker;

    public BlockedFileReplacement(string path)
    {
        _path = path;
        _backup = path + "." + Guid.NewGuid().ToString("N") + ".backup";
        _marker = Path.Combine(path, "replacement-blocker");

        // Unix permits renaming over an open file. A nonempty directory at the
        // destination reliably rejects File.Move(..., overwrite: true) instead.
        File.Move(_path, _backup);
        try
        {
            Directory.CreateDirectory(_path);
            File.WriteAllText(_marker, "Block replacement until the test scope ends.");
        }
        catch
        {
            if (Directory.Exists(_path))
            {
                File.Delete(_marker);
                Directory.Delete(_path);
            }
            File.Move(_backup, _path);
            throw;
        }
    }

    public void Dispose()
    {
        // Restore the test's real file before verifying disk state or retrying the edit.
        File.Delete(_marker);
        Directory.Delete(_path);
        File.Move(_backup, _path);
    }
}
