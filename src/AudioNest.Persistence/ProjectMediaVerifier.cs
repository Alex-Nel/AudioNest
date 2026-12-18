using System.Buffers;
using System.Security.Cryptography;
using AudioNest.Application;
using AudioNest.Hardware;

namespace AudioNest.Persistence;

/// <summary>One verification scope per open/save. Never reuse a digest across operations.</summary>
internal sealed class ProjectMediaVerifier(CancellationToken token)
{
    private readonly Dictionary<string, string> _verified = new(StringComparer.Ordinal);
    private HashSet<(string Extension, long Bytes)>? _sizes;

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
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var expected = PortableMedia.ExpectedHash(path);
        if (!_verified.TryGetValue(path, out var digest))
        {
            // No possible existing copy: compute its name while writing the
            // staging file. Repeated saves still verify existing bytes first,
            // without requiring enough free space for a second copy.
            _sizes ??= ExistingSizes(directory);
            if (!_sizes.Contains((extension, source.Length)))
            {
                var copy = await CopyAsync(source, path, directory, extension, expected, null);
                _sizes.Add((extension, source.Length));
                return copy;
            }

            digest = await HashAsync(source);
            // A reopened project's only original may itself have been changed.
            // Do not bless the new bytes by silently assigning them a new name.
            if (expected is not null) RequireMatch(path, expected, digest);
            _verified.Add(path, digest);
        }

        var destination = Path.Combine(directory, digest + extension);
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

        return await CopyAsync(source, path, directory, extension, digest, replace);
    }

    // Size is only a hint for choosing the I/O path, never proof of identity.
    private HashSet<(string, long)> ExistingSizes(string directory)
    {
        var sizes = new HashSet<(string, long)>();
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            token.ThrowIfCancellationRequested();
            if (PortableMedia.ExpectedHash(file.FullName) is not null)
                sizes.Add((file.Extension.ToLowerInvariant(), file.Length));
        }
        return sizes;
    }

    private async Task<string> CopyAsync(FileStream source, string path, string directory, string extension,
        string? expected, bool? replace)
    {
        // Repair only from a verified source. Keep the previous entry in place
        // until the entire replacement has been written, checked and flushed.
        var length = source.Length;
        var modified = File.GetLastWriteTimeUtc(path);
        AudioDiskSpace.Require(directory, length, "project media");
        var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            source.Position = 0;
            string digest;
            await using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                digest = await HashAsync(source, target);
                if (expected is not null) RequireMatch(path, expected, digest);
                if (target.Length != length || source.Length != length || File.GetLastWriteTimeUtc(path) != modified)
                    throw new IOException("The source changed while saving. Please retry.");
                target.Flush(true);
            }

            token.ThrowIfCancellationRequested();
            var destination = Path.Combine(directory, digest + extension);
            // An existing truncated copy may have a different size. Only
            // replace a file we have confirmed needs repair.
            if (replace is null && File.Exists(destination))
            {
                await using var existing = File.OpenRead(destination);
                if (existing.Length == length && await HashAsync(existing) == digest)
                {
                    _verified[path] = _verified[destination] = digest;
                    return destination;
                }
                replace = true;
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp, destination, overwrite: replace ?? false);
            _verified[path] = digest;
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
