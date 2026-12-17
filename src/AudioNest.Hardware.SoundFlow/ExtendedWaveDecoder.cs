using System.Buffers.Binary;

namespace AudioNest.Hardware.SoundFlow;

// RF64 and BW64 use a ds64 chunk instead of RIFF's 32-bit sizes. Keep all
// offsets in bytes until we have validated the audio frame alignment.
internal sealed class ExtendedWaveDecoder(Stream stream, PcmFormat format, int width, bool floating, long bytes)
    : IAudioFileDecoder
{
    private readonly byte[] _block = new byte[65536];
    private long _remaining = bytes;
    public PcmFormat Format => format;

    public static ExtendedWaveDecoder? TryOpen(Stream input)
    {
        Span<byte> id = stackalloc byte[4];
        if (input.Length < 4) return null;
        input.ReadExactly(id);
        if (!id.SequenceEqual("RF64"u8) && !id.SequenceEqual("BW64"u8))
        {
            input.Position = 0;
            return null;
        }

        using var reader = new BinaryReader(input, System.Text.Encoding.ASCII, leaveOpen: true);
        if (reader.ReadUInt32() != uint.MaxValue || reader.ReadUInt32() != Tag("WAVE"u8) ||
            reader.ReadUInt32() != Tag("ds64"u8)) throw Invalid();
        var dsSize = reader.ReadUInt32();
        var riffSize = reader.ReadInt64();
        var dataSize = reader.ReadInt64();
        var frames = reader.ReadInt64();
        var entries = reader.ReadUInt32();
        if (riffSize < 40 || riffSize > input.Length - 8 || dataSize < 0 || frames < 0 ||
            dsSize < 28L + entries * 12L) throw Invalid();
        var end = riffSize + 8;
        var table = input.Position;
        input.Position = 20L + dsSize + (dsSize & 1);
        PcmFormat pcm = default;
        int width = 0;
        bool floating = false;
        while (input.Position <= end - 8)
        {
            var tag = reader.ReadUInt32();
            long length = reader.ReadUInt32();
            var start = input.Position;
            if (tag == Tag("data"u8))
            {
                if (width == 0 || (length != uint.MaxValue && length != dataSize) ||
                    dataSize > end - start) throw Invalid();
                var stride = pcm.Channels * width;
                if (dataSize % stride != 0 || (frames != 0 && frames != dataSize / stride)) throw Invalid();
                return new(input, pcm, width, floating, dataSize);
            }
            if (length == uint.MaxValue)
            {
                // Oversized ancillary chunks appear in order in the ds64 table.
                if (entries == 0) throw Invalid();
                entries--;
                input.Position = table;
                if (reader.ReadUInt32() != tag) throw Invalid();
                length = reader.ReadInt64();
                table = input.Position;
                input.Position = start;
            }
            if (length < 0 || length > end - start) throw Invalid();
            if (tag == Tag("fmt "u8))
            {
                if (length < 16 || width != 0) throw Invalid();
                var encoding = reader.ReadUInt16();
                var channels = reader.ReadUInt16();
                pcm = new(reader.ReadInt32(), channels);
                pcm.Validate();
                reader.ReadUInt32(); // Average bytes per second.
                var alignment = reader.ReadUInt16();
                var bits = reader.ReadUInt16();
                if (encoding == 0xfffe)
                {
                    if (length < 40 || reader.ReadUInt16() < 22 || reader.ReadUInt16() > bits) throw Invalid();
                    reader.ReadUInt32(); // Channel mask.
                    var subtype = new Guid(reader.ReadBytes(16));
                    if (subtype == new Guid("00000001-0000-0010-8000-00aa00389b71")) encoding = 1;
                    else if (subtype == new Guid("00000003-0000-0010-8000-00aa00389b71")) encoding = 3;
                }
                floating = encoding == 3;
                if (!(encoding == 1 && bits is 8 or 16 or 24 or 32 || floating && bits is 32 or 64))
                    throw new NotSupportedException("This WAV encoding is not supported. Use PCM or IEEE float.");
                width = bits / 8;
                if (alignment != width * channels) throw Invalid();
            }
            input.Position = checked(start + length + (length & 1));
        }
        throw Invalid();
    }

    private static uint Tag(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    private static InvalidDataException Invalid() => new("Invalid or incomplete 64-bit WAV file.");

    public int Read(Span<float> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (destination.IsEmpty || destination.Length % Format.Channels != 0)
            throw new ArgumentException("Provide a nonempty buffer of complete frames.", nameof(destination));
        var stride = width * Format.Channels;
        var count = (int)Math.Min(_remaining / stride, Math.Min(destination.Length / Format.Channels, _block.Length / stride));
        var block = _block.AsSpan(0, count * stride);
        stream.ReadExactly(block);
        _remaining -= block.Length;
        for (var i = 0; i < count * Format.Channels; i++)
        {
            var sample = block[(i * width)..];
            destination[i] = width switch
            {
                1 => (sample[0] - 128) / 128f,
                2 => BinaryPrimitives.ReadInt16LittleEndian(sample) / 32768f,
                3 => (sample[0] | sample[1] << 8 | (sbyte)sample[2] << 16) / 8388608f,
                4 when floating => BinaryPrimitives.ReadSingleLittleEndian(sample),
                4 => BinaryPrimitives.ReadInt32LittleEndian(sample) / 2147483648f,
                _ => (float)BinaryPrimitives.ReadDoubleLittleEndian(sample)
            };
        }
        return count;
    }

    public void Dispose() => stream.Dispose();
}
