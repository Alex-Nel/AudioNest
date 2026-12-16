using AudioNest.Hardware;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace AudioNest.Audio;

// PCM comes first, followed by waveform levels and an optional persistent checksum.
// All positional I/O is on preparation/reader workers, never the device callback.
internal sealed class DiskPcm(SafeFileHandle file, PcmFormat format, long frames, PlaybackIo io) : IAudioSource, IOfflineAudioReader
{
    internal PlaybackIo Io => io;
    internal const int HeaderBytes = 64;
    internal SafeFileHandle File => file;
    internal long DataEnd => checked(HeaderBytes + FrameCount * Format.Channels * sizeof(float));
    public PcmFormat Format => format;
    public long FrameCount => frames;
    public IRealtimeAudioReader Realtime => new PageReader(this);
    public IOfflineAudioReader Offline => this;
    public void Close() => file.Dispose();

    internal void Seal(long end)
    {
        Span<byte> header = stackalloc byte[HeaderBytes];
        header.Clear();
        "ANPCM001"u8.CopyTo(header);
        BitConverter.TryWriteBytes(header[8..], Format.SampleRate);
        BitConverter.TryWriteBytes(header[12..], Format.Channels);
        BitConverter.TryWriteBytes(header[16..], FrameCount);
        BitConverter.TryWriteBytes(header[24..], DataEnd);
        BitConverter.TryWriteBytes(header[32..], end);
        Guid.NewGuid().TryWriteBytes(header[40..]);
        RandomAccess.Write(file, header, 0);
        Span<byte> check = stackalloc byte[HeaderBytes];
        ReadExactly(file, 0, check);
        if (!check.SequenceEqual(header) || RandomAccess.GetLength(file) != end)
            throw new InvalidDataException("Invalid audio cache. Reopen the original media.");
    }

    internal static void ReadExactly(SafeFileHandle handle, long offset, Span<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var count = RandomAccess.Read(handle, bytes, offset);
            if (count == 0) throw new EndOfStreamException("Incomplete audio cache. Reopen the original media.");
            bytes = bytes[count..];
            offset += count;
        }
    }

    public void Read(long startFrame, Span<float> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        io.Yield(cancellationToken);
        ReadPage(startFrame, destination);
    }

    internal void ReadPage(long startFrame, Span<float> destination)
    {
        if (startFrame < 0 || destination.Length % Format.Channels != 0 ||
            startFrame > FrameCount - destination.Length / Format.Channels)
            throw new ArgumentOutOfRangeException(nameof(startFrame));
        ReadExactly(file, checked(HeaderBytes + startFrame * Format.Channels * sizeof(float)), MemoryMarshal.AsBytes(destination));
    }
}
