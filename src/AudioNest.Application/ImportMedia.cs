using System.Buffers;
using AudioNest.Domain;

namespace AudioNest.Application;

// Worker-only. Compare originals, not decoded samples: different encodings
// or metadata must retain their own bytes when the project is saved.
internal static class ImportMedia
{
    public static AudioAsset? FindMatch(AudioProject project, FileStream input, CancellationToken token)
    {
        var length = input.Length;
        foreach (var asset in project.Assets)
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
