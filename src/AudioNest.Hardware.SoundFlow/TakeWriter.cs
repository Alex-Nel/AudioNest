using System.Runtime.InteropServices;
using AudioNest.Hardware;

namespace AudioNest.Hardware.SoundFlow;

// Single producer (capture), single consumer (file writer). Neither the disk
// nor a slow UI can stall capture. A full ring is an explicit failed take.
internal sealed class TakeWriter : IDisposable
{
    private const int Header = 56;
    private readonly FileStream _file;
    private readonly PcmFormat _format;
    private readonly float[] _ring;
    private readonly Thread _worker;
    private long _written;
    private long _published;
    private volatile bool _done;
    private volatile bool _overflow;
    private volatile Exception? _failure;
    private bool _closed;
    public long FrameLimit { get; }
    internal long PendingSamples => Volatile.Read(ref _published) - Volatile.Read(ref _written);
    public bool ShouldStop => _overflow || _failure is not null || Volatile.Read(ref _published) / _format.Channels >= FrameLimit;

    public TakeWriter(string path, PcmFormat format, long maxBytes = uint.MaxValue)
    {
        format.Validate();
        _format = format;
        _ring = new float[format.SampleRate * format.Channels * 2];
        FrameLimit = (Math.Min(maxBytes, uint.MaxValue) - Header) / (sizeof(float) * format.Channels);
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536);
        try
        {
            WriteHeader(0);
            _worker = new Thread(Drain) { IsBackground = true, Name = "AudioNest take writer" };
            _worker.Start();
        }
        catch { _file.Dispose(); throw; }
    }

    public int Append(ReadOnlySpan<float> samples)
    {
        if (ShouldStop || _done) return 0;
        var start = _published;
        var count = (int)Math.Min(samples.Length, FrameLimit * _format.Channels - start);
        if (count % _format.Channels != 0 || start - Volatile.Read(ref _written) + count > _ring.Length)
        {
            _overflow = true;
            return 0;
        }
        var offset = (int)(start % _ring.Length);
        var first = Math.Min(count, _ring.Length - offset);
        samples[..first].CopyTo(_ring.AsSpan(offset));
        samples[first..count].CopyTo(_ring);
        Volatile.Write(ref _published, start + count);
        return count;
    }

    private void Drain()
    {
        try
        {
            while (true)
            {
                var done = _done;
                var remaining = Volatile.Read(ref _published) - _written;
                if (remaining == 0)
                {
                    if (done) break;
                    Thread.Sleep(3);
                    continue;
                }
                var offset = (int)(_written % _ring.Length);
                var count = (int)Math.Min(remaining, _ring.Length - offset);
                _file.Write(MemoryMarshal.AsBytes(_ring.AsSpan(offset, count)));
                Volatile.Write(ref _written, _written + count);
            }
        }
        catch (Exception error) { _failure = error; }
    }

    // IEEE float WAV retains the F32 samples received from SoundFlow. Both
    // classic RIFF size fields and the fact chunk are bounded before enqueue.
    private void WriteHeader(long samples)
    {
        var bytes = checked((uint)(samples * sizeof(float)));
        _file.Position = 0;
        using var writer = new BinaryWriter(_file, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(bytes + Header - 8);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)3);
        writer.Write((ushort)_format.Channels);
        writer.Write(_format.SampleRate);
        writer.Write(_format.SampleRate * _format.Channels * sizeof(float));
        writer.Write((ushort)(_format.Channels * sizeof(float)));
        writer.Write((ushort)32);
        writer.Write("fact"u8);
        writer.Write(4);
        writer.Write(checked((uint)(samples / _format.Channels)));
        writer.Write("data"u8);
        writer.Write(bytes);
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _done = true;
        _worker.Join();
        try
        {
            WriteHeader(_written);
            _file.Flush(true);
            if (_failure is not null) throw new IOException("Writing the take failed.", _failure);
            if (_overflow) throw new IOException("Recording stopped because the audio writer fell behind. Only the captured prefix was saved.");
        }
        finally { _file.Dispose(); }
    }
}
