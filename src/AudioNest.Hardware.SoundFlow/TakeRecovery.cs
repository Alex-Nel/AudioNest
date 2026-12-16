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
                if (new FileInfo(marker).Length != "AudioNestTake1"u8.Length) continue;
                var version = File.ReadAllBytes(marker).AsSpan();
                var legacy = version.SequenceEqual("AudioNestTake1"u8);
                if (!legacy && !version.SequenceEqual("AudioNestTake2"u8)) continue;
                if (!Repair(file, legacy)) continue;
                File.Delete(marker);
                recovered.Add(path);
            }
            catch (IOException) { } // Active in another editor or unavailable. Leave for next startup.
            catch (UnauthorizedAccessException) { }
        }
        return recovered;
    }

    private static bool Repair(FileStream file, bool legacy)
    {
        var size = legacy ? WaveHeader.LegacyTakeBytes : WaveHeader.TakeBytes;
        if (file.Length <= size || (legacy && file.Length > uint.MaxValue)) return false;
        Span<byte> header = stackalloc byte[size];
        file.ReadExactly(header);
        var format = new PcmFormat(BinaryPrimitives.ReadInt32LittleEndian(header[^32..]),
            BinaryPrimitives.ReadUInt16LittleEndian(header[^34..]));
        try { format.Validate(); }
        catch (ArgumentOutOfRangeException) { return false; }
        // Only the container ID, reserved chunk and counts change on finalization.
        using var expected = new MemoryStream(size);
        WaveHeader.Float32(format, 0, legacy).Write(expected);
        var initial = expected.GetBuffer().AsSpan();
        if (!legacy)
        {
            if (!header[..4].SequenceEqual("RIFF"u8) && !header[..4].SequenceEqual("RF64"u8)) return false;
            if (!header[12..16].SequenceEqual("JUNK"u8) && !header[12..16].SequenceEqual("ds64"u8)) return false;
            initial[..4].CopyTo(header);
            initial[12..16].CopyTo(header[12..]);
            initial[20..44].CopyTo(header[20..]);
        }
        initial[4..8].CopyTo(header[4..]);
        header[^12..^8].Clear();
        header[^4..].Clear();
        if (!header.SequenceEqual(initial)) return false;

        var stride = format.Channels * sizeof(float);
        var frames = (file.Length - size) / stride;
        if (frames == 0) return false;
        file.SetLength(size + frames * stride);
        file.Position = 0;
        WaveHeader.Float32(format, frames, legacy).Write(file);
        file.Flush(true);
        return true;
    }
}
