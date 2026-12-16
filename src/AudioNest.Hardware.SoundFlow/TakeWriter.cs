using System.Runtime.InteropServices;
using AudioNest.Hardware;

namespace AudioNest.Hardware.SoundFlow;

// Single producer (capture), single consumer (file writer). Neither the disk
// nor a slow UI can stall capture. A full ring is an explicit failed take.
internal sealed class TakeWriter : IDisposable
{
    internal const int Header = 56;
    private readonly string _marker;
    private readonly Action _checkSpace;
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

    public TakeWriter(string path, PcmFormat format, long maxBytes = uint.MaxValue, Action? checkSpace = null)
    {
        format.Validate();
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        _checkSpace = checkSpace ?? (() => AudioDiskSpace.Require(directory,
            4L * format.SampleRate * format.Channels * sizeof(float), "recording"));
        _marker = path + ".pending";
        _checkSpace();
        _format = format;
        _ring = new float[format.SampleRate * format.Channels * 2];
        FrameLimit = (Math.Min(maxBytes, uint.MaxValue) - Header) / (sizeof(float) * format.Channels);
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536);
        try
        {
            WriteHeader(_file, format, 0);
            _file.Flush(true);
            using (var marker = new FileStream(_marker, FileMode.CreateNew, FileAccess.Write))
            {
                marker.Write("AudioNestTake1"u8);
                marker.Flush(true);
            }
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
            var interval = _format.SampleRate * _format.Channels;
            long checkpoint = interval;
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
                if (_written >= checkpoint)
                {
                    _file.Flush(true);
                    _checkSpace();
                    checkpoint = _written + interval;
                }
            }
        }
        catch (Exception error) { _failure = error; }
    }

    // IEEE float WAV retains the F32 samples received from SoundFlow. Both
    // classic RIFF size fields and the fact chunk are bounded before enqueue.
    internal static void WriteHeader(Stream file, PcmFormat format, long samples)
    {
        var bytes = checked((uint)(samples * sizeof(float)));
        file.Position = 0;
        using var writer = new BinaryWriter(file, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(bytes + Header - 8);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)3);
        writer.Write((ushort)format.Channels);
        writer.Write(format.SampleRate);
        writer.Write(format.SampleRate * format.Channels * sizeof(float));
        writer.Write((ushort)(format.Channels * sizeof(float)));
        writer.Write((ushort)32);
        writer.Write("fact"u8);
        writer.Write(4);
        writer.Write(checked((uint)(samples / format.Channels)));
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
            WriteHeader(_file, _format, _written);
            _file.Flush(true);
            if (_failure is not null) throw new IOException($"Writing the take failed: {_failure.Message}", _failure);
            File.Delete(_marker);
            if (_overflow) throw new IOException("Recording stopped because the audio writer fell behind. Only the captured prefix was saved.");
        }
        finally { _file.Dispose(); }
    }
}
