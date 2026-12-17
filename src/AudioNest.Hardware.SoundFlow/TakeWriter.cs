using System.Runtime.InteropServices;
using AudioNest.Hardware;

namespace AudioNest.Hardware.SoundFlow;

// Single producer (capture), single consumer (file writer). Neither the disk
// nor a slow UI can stall capture. A full ring is an explicit failed take.
internal sealed class TakeWriter : IDisposable
{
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
    private long _dropped;
    internal WriterMetrics Metrics
    {
        get
        {
            // Overflow rejects new input but still drains the accepted prefix.
            // A dead consumer instead strands every unwritten frame, including
            // any publication racing the fault. Never count that tail twice.
            var stopped = _failure is not null;
            var pending = Math.Max(0, PendingSamples) / _format.Channels;
            var rejected = Volatile.Read(ref _dropped);
            return stopped ? new(0, rejected + pending, true) : new(pending, rejected, _overflow);
        }
    }

    private volatile Exception? _failure;
    private bool _closed;
    public long FrameLimit { get; }
    internal long PendingSamples => Volatile.Read(ref _published) - Volatile.Read(ref _written);
    public bool ShouldStop => _overflow || _failure is not null || Volatile.Read(ref _published) / _format.Channels >= FrameLimit;

    public TakeWriter(string path, PcmFormat format, long maxBytes = long.MaxValue, Action? checkSpace = null)
    {
        format.Validate();
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        _checkSpace = checkSpace ?? (() => AudioDiskSpace.Require(directory,
            4L * format.SampleRate * format.Channels * sizeof(float), "recording"));
        _marker = path + ".pending";
        _checkSpace();
        _format = format;
        _ring = new float[format.SampleRate * format.Channels * 2];
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, WaveHeader.TakeBytes);
        FrameLimit = (maxBytes - WaveHeader.TakeBytes) / (sizeof(float) * format.Channels);
        _file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536);
        try
        {
            WriteHeader(_file, format, 0);
            _file.Flush(true);
            using (var marker = new FileStream(_marker, FileMode.CreateNew, FileAccess.Write))
            {
                marker.Write("AudioNestTake2"u8);
                marker.Flush(true);
            }
            _worker = new Thread(Drain) { IsBackground = true, Name = "AudioNest take writer" };
            _worker.Start();
        }
        catch { _file.Dispose(); throw; }
    }

    public int Append(ReadOnlySpan<float> samples)
    {
        if (_done) return 0;
        if (ShouldStop)
        {
            if (_overflow || _failure is not null) Interlocked.Add(ref _dropped, samples.Length / _format.Channels);
            return 0;
        }
        var start = _published;
        var count = (int)Math.Min(samples.Length, FrameLimit * _format.Channels - start);
        if (count % _format.Channels != 0 || start - Volatile.Read(ref _written) + count > _ring.Length)
        {
            Interlocked.Add(ref _dropped, count / _format.Channels);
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

    internal static void WriteHeader(Stream file, PcmFormat format, long samples)
    {
        file.Position = 0;
        WaveHeader.Float32(format, samples / format.Channels).Write(file);
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _done = true;
        _worker.Join();
        try
        {
            using (_file)
            {
                WriteHeader(_file, _format, _written);
                _file.Flush(true);
            }
            if (_failure is not null) throw new IOException($"Writing the take failed: {_failure.Message}", _failure);
            File.Delete(_marker);
            if (_overflow) throw new IOException("Recording stopped because the audio writer fell behind. Only the captured prefix was saved.");
        }
        catch (Exception error)
        {
            _failure ??= error;
            throw;
        }
    }
}
