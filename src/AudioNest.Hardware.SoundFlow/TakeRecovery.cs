using System.Buffers.Binary;

namespace AudioNest.Hardware.SoundFlow;

/// <summary>Repair only marked AudioNest captures, never arbitrary imported WAVs.</summary>
public static class TakeRecovery
{
    public static IReadOnlyList<string> Recover(string directory)
    {
        var recovered = new List<string>();
        if (!Directory.Exists(directory)) return recovered;
        foreach (var marker in Directory.EnumerateFiles(directory, "Take-*.wav.pending"))
        {
            var path = marker[..^".pending".Length];
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length != 53 || !Guid.TryParseExact(name.AsSpan(21), "N", out _)) continue;
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                    (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0) continue;
                using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                if (new FileInfo(marker).Length != "AudioNestTake1"u8.Length ||
                    !File.ReadAllBytes(marker).AsSpan().SequenceEqual("AudioNestTake1"u8)) continue;
                if (!Repair(file)) continue;
                File.Delete(marker);
                recovered.Add(path);
            }
            catch (IOException) { } // Active in another editor or unavailable. Leave for next startup.
            catch (UnauthorizedAccessException) { }
        }
        return recovered;
    }

    private static bool Repair(FileStream file)
    {
        if (file.Length is <= TakeWriter.Header or > uint.MaxValue) return false;
        Span<byte> header = stackalloc byte[TakeWriter.Header];
        file.ReadExactly(header);
        var format = new PcmFormat(BinaryPrimitives.ReadInt32LittleEndian(header[24..]),
            BinaryPrimitives.ReadUInt16LittleEndian(header[22..]));
        try { format.Validate(); }
        catch (ArgumentOutOfRangeException) { return false; }
        // Finalization may have been interrupted between any of the three size writes.
        header.Slice(4, 4).Clear();
        header.Slice(44, 4).Clear();
        header.Slice(52, 4).Clear();
        using var expected = new MemoryStream(TakeWriter.Header);
        TakeWriter.WriteHeader(expected, format, 0);
        expected.GetBuffer().AsSpan(4, 4).Clear();
        if (!header.SequenceEqual(expected.GetBuffer())) return false;

        var stride = format.Channels * sizeof(float);
        var frames = (file.Length - TakeWriter.Header) / stride;
        if (frames == 0) return false;
        file.SetLength(TakeWriter.Header + frames * stride);
        TakeWriter.WriteHeader(file, format, frames * format.Channels);
        file.Flush(true);
        return true;
    }
}
