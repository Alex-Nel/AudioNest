using System.Buffers;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Application;

// Worker-only. Compare originals, not decoded samples: different encodings
// or metadata must retain their own bytes when the project is saved.
internal static class ImportMedia
{
    // A zero length is local to staging: the decoder supplies the real frame
    // count before a new asset can enter the project.
    public static async Task<AudioAsset> StageAsync(string workspace, string path, IEnumerable<AudioAsset> candidates,
        List<(Guid Id, string Path)> created, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        var match = FindMatch(candidates, input, token);
        if (match is not null) return match;

        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(workspace);
        AudioDiskSpace.Require(workspace, input.Length, "imported media");
        var id = Guid.NewGuid();
        var owned = Path.Combine(workspace, $"{id:N}{Path.GetExtension(path)}");
        await using var output = new FileStream(owned, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        created.Add((id, owned));
        input.Position = 0;
        await input.CopyToAsync(output, token);
        return new(id, owned, 0);
    }

    private static AudioAsset? FindMatch(IEnumerable<AudioAsset> assets, FileStream input, CancellationToken token)
    {
        var length = input.Length;
        foreach (var asset in assets)
        {
            token.ThrowIfCancellationRequested();
            var file = new FileInfo(asset.Path);
            FileStream candidate;
            try
            {
                if (!file.Exists || file.Length != length) continue;
                candidate = file.OpenRead();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // An unavailable original is never a safe source for a new clip.
                continue;
            }

            using (candidate)
            {
                if (candidate.Length == length && Matches(input, candidate, length, token)) return asset;
            }
        }
        return null;
    }

    // Reject different files as soon as a block differs. Even multi-gigabyte
    // matches use bounded scratch space and never require a staging file.
    private static bool Matches(FileStream input, FileStream candidate, long length, CancellationToken token)
    {
        const int blockSize = 128 * 1024;
        var scratch = ArrayPool<byte>.Shared.Rent(2 * blockSize);
        try
        {
            input.Position = 0;
            for (long remaining = length; remaining > 0;)
            {
                token.ThrowIfCancellationRequested();
                var count = (int)Math.Min(blockSize, remaining);
                var left = scratch.AsSpan(0, count);
                var right = scratch.AsSpan(blockSize, count);
                input.ReadExactly(left);
                candidate.ReadExactly(right);
                if (!left.SequenceEqual(right)) return false;
                remaining -= count;
            }
            return input.Length == length && candidate.Length == length;
        }
        finally { ArrayPool<byte>.Shared.Return(scratch); }
    }
}
