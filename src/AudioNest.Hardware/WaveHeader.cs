using System.Text;

namespace AudioNest.Hardware;

/// <summary>One WAV layout decision for both size preflight and writing.</summary>
public sealed class WaveHeader
{
    public const int LegacyTakeBytes = 56;
    public const int TakeBytes = LegacyTakeBytes + 36;
    private readonly PcmFormat _format;
    private readonly long _frames;
    private readonly int _sampleBytes;
    private readonly bool _extended;
    private readonly bool _reserve;
    public long DataBytes { get; }
    public long FileBytes { get; }

    public static WaveHeader Pcm16(PcmFormat format, long frames) => new(format, frames, false, false);
    public static WaveHeader Float32(PcmFormat format, long frames, bool legacy = false) => new(format, frames, true, legacy);

    private WaveHeader(PcmFormat format, long frames, bool floating, bool legacy)
    {
        format.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(frames);
        _format = format;
        _frames = frames;
        _sampleBytes = floating ? sizeof(float) : sizeof(short);
        _reserve = floating && !legacy;
        var headerBytes = floating ? (_reserve ? TakeBytes : LegacyTakeBytes) : 44;
        DataBytes = checked(frames * format.Channels * _sampleBytes);
        _extended = DataBytes > uint.MaxValue - (headerBytes - 8);
        if (_extended && legacy) throw new InvalidDataException("Invalid legacy recording size.");
        FileBytes = checked(DataBytes + headerBytes + (_extended && !_reserve ? 36 : 0));
    }

    public void Write(Stream stream)
    {
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(_extended ? "RF64"u8 : "RIFF"u8);
        writer.Write(_extended ? uint.MaxValue : (uint)(FileBytes - 8));
        writer.Write("WAVE"u8);
        // Reserve exactly the ds64 footprint in an open-ended take. Promotion
        // at finalization never moves the sample payload or changes its offset.
        if (_extended || _reserve)
        {
            writer.Write(_extended ? "ds64"u8 : "JUNK"u8);
            writer.Write(28);
            writer.Write(_extended ? FileBytes - 8 : 0L);
            writer.Write(_extended ? DataBytes : 0L);
            writer.Write(_extended ? _frames : 0L);
            writer.Write(0); // No additional oversized chunks.
        }
        var floating = _sampleBytes == sizeof(float);
        var stride = _format.Channels * _sampleBytes;
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((ushort)(floating ? 3 : 1));
        writer.Write((ushort)_format.Channels);
        writer.Write(_format.SampleRate);
        writer.Write(_format.SampleRate * stride);
        writer.Write((ushort)stride);
        writer.Write((ushort)(_sampleBytes * 8));
        if (floating)
        {
            writer.Write("fact"u8);
            writer.Write(4);
            writer.Write((uint)Math.Min(_frames, uint.MaxValue));
        }
        writer.Write("data"u8);
        writer.Write(_extended ? uint.MaxValue : (uint)DataBytes);
    }
}
