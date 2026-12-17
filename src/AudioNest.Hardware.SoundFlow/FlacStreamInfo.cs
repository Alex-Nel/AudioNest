using System.Buffers.Binary;

namespace AudioNest.Hardware.SoundFlow;

internal static class FlacStreamInfo
{
    // fLaC, metadata header, block and frame sizes, then a packed 64-bit
    // sample rate / channels / depth / total samples field.
    private const int PackedOffset = 18;

    private static long? ReadPacked(FileStream file)
    {
        Span<byte> header = stackalloc byte[PackedOffset + 8];
        if (file.Length < header.Length) return null;
        file.Position = 0;
        file.ReadExactly(header);
        file.Position = 0;
        if (!header[..4].SequenceEqual("fLaC"u8)) return null;
        if ((BinaryPrimitives.ReadUInt32BigEndian(header[4..]) & 0x7fffffff) != 34 || file.Length < 42)
            throw new InvalidDataException("Invalid FLAC STREAMINFO block.");
        return BinaryPrimitives.ReadInt64BigEndian(header[PackedOffset..]);
    }

    internal static long ExpectedFrames(FileStream file, int outputRate)
    {
        // MiniAudio can resample inside the decoder. STREAMINFO counts native
        // frames only; comparing them to resampled frames would reject valid files.
        var packed = ReadPacked(file) ?? 0;
        return packed >>> 44 == outputRate ? packed & FlacLimits.MaxFrames : 0;
    }

    internal static void Complete(FileStream file, long frames)
    {
        FlacLimits.RequireFrameCount(frames);
        var packed = ReadPacked(file) ?? throw new InvalidDataException("Missing FLAC STREAMINFO block.");
        Span<byte> field = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(field, (packed & ~FlacLimits.MaxFrames) | frames);
        file.Position = PackedOffset;
        file.Write(field);
    }
}
