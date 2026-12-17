using System.Buffers;
using System.Security.Cryptography;
using AudioNest.Application;
using AudioNest.Hardware;

namespace AudioNest.Persistence;

/// <summary>One verification scope per open/save. Never reuse a digest across operations.</summary>
internal sealed class ProjectMediaVerifier(CancellationToken token)
{
    private readonly Dictionary<string, string> _verified = new(StringComparer.Ordinal);

    public async Task VerifyAsync(string path)
    {
        if (PortableMedia.ExpectedHash(path) is not { } expected || _verified.ContainsKey(path)) return;

        await using var source = File.OpenRead(path);
        var actual = await HashAsync(source);
        RequireMatch(path, expected, actual);
        _verified.Add(path, actual);
    }

    public async Task<string> EnsureCopyAsync(string path, string directory)
    {
        path = Path.GetFullPath(path);
        await using var source = File.OpenRead(path);
        if (!_verified.TryGetValue(path, out var digest))
        {
            digest = await HashAsync(source);
            // A reopened project's only original may itself have been changed.
            // Do not bless the new bytes by silently assigning them a new name.
            if (PortableMedia.ExpectedHash(path) is { } expected) RequireMatch(path, expected, digest);
            _verified.Add(path, digest);
        }

        var destination = Path.Combine(directory, digest + Path.GetExtension(path).ToLowerInvariant());
        if (_verified.TryGetValue(destination, out var known) && known == digest) return destination;

        var replace = File.Exists(destination);
        if (replace)
        {
            await using var existing = File.OpenRead(destination);
            if (existing.Length == source.Length && await HashAsync(existing) == digest)
            {
                _verified[destination] = digest;
                return destination;
            }
        }

        // Repair only from a verified source. Keep the previous entry in place
        // until the entire replacement has been written, checked and flushed.
        AudioDiskSpace.Require(directory, source.Length, "project media");
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            source.Position = 0;
            await using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                RequireMatch(path, digest, await HashAsync(source, target));
                target.Flush(true);
            }

            token.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: replace);
            _verified[destination] = digest;
            return destination;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Hash as we copy, avoiding a third pass over large files. This also catches
    // sources that change between naming the destination and streaming the copy.
    private async Task<string> HashAsync(Stream source, Stream? copy = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                var count = await source.ReadAsync(block.AsMemory(), token);
                if (count == 0) break;
                hash.AppendData(block, 0, count);
                if (copy is not null) await copy.WriteAsync(block.AsMemory(0, count), token);
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(block); }
    }

    private static void RequireMatch(string path, string expected, string actual)
    {
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Project audio has changed or is damaged: {Path.GetFileName(path)}. " +
                "Restore the original file and try again.");
    }
}
