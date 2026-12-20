using System.Runtime.InteropServices;

namespace AudioNest.Audio;

// The overview stays resident. The file stores 256-frame extrema followed by
// successive 16:1 reductions. Only a worker reads PCM for partial edge windows.
internal sealed class DiskWaveform : IExactWaveform
{
    private const int Base = WaveformBin.Frames;
    private const int Fanout = 16;
    private const int OverviewBins = 1024;
    private const int BytesPerBin = 4 * sizeof(float); // Stereo and folded mono min/max.
    private readonly DiskPcm _pcm;
    private readonly WeakReference<DiskWaveform> _identity;
    private readonly WaveformTiles _tiles;
    private readonly List<(long Offset, long Width)> _levels = [];
    private readonly WaveformBin[] _overview;
    private readonly long _width;
    private readonly long _end;
    public IAudioSource Source => _pcm;

    internal static DiskWaveform Open(DiskPcm pcm, WaveformTiles tiles, long end, CancellationToken token)
    {
        var waveform = new DiskWaveform(pcm, tiles);
        if (waveform._end != end) throw new InvalidDataException("Invalid cached waveform length.");

        waveform.LoadOverview(token);
        return waveform;
    }

    // Compute the same layout for creation and reopening. Never trust a cached
    // offset or allocate the entire pyramid based on a file's reported length.
    private DiskWaveform(DiskPcm pcm, WaveformTiles tiles)
    {
        _pcm = pcm;
        _identity = new(this);
        _tiles = tiles;

        long width = Base;
        var offset = pcm.DataEnd;
        while (true)
        {
            var count = 1 + (pcm.FrameCount - 1) / width;
            _levels.Add((offset, width));
            offset = checked(offset + count * BytesPerBin);
            if (count <= OverviewBins)
            {
                _end = offset;
                _width = width;
                _overview = new WaveformBin[count];
                break;
            }
            width = checked(width * Fanout);
        }
    }

    public DiskWaveform(DiskPcm pcm, WaveformTiles tiles, CancellationToken token) : this(pcm, tiles)
    {
        var channels = pcm.Format.Channels;
        using var rental = new OfflineScratch(8192 * channels);
        var samples = rental.Buffer;
        var peaks = new WaveformBin[OverviewBins];
        var end = pcm.DataEnd;

        // Scan PCM once. All coarser levels reduce already-written bins.
        for (long at = 0; at < pcm.FrameCount;)
        {
            var frames = (int)Math.Min(8192, pcm.FrameCount - at);
            pcm.Read(at, samples.AsSpan(0, frames * channels), token);
            for (var i = 0; i < frames; i += Base)
                peaks[i / Base] = WaveformBin.Scan(samples.AsSpan(i * channels, Math.Min(Base, frames - i) * channels), channels);
            Append(peaks.AsSpan(0, (frames + Base - 1) / Base));
            at += frames;
        }

        for (var level = 1; level < _levels.Count; level++)
        {
            var (offset, width) = _levels[level - 1];
            var count = 1 + (pcm.FrameCount - 1) / width;
            for (long i = 0; i < count; i += peaks.Length)
            {
                token.ThrowIfCancellationRequested();
                var n = (int)Math.Min(peaks.Length, count - i);
                Read(offset, i, peaks.AsSpan(0, n), token);
                for (var j = 0; j < n; j += Fanout)
                {
                    var sum = default(WaveformBin);
                    for (var k = j; k < Math.Min(j + Fanout, n); k++) sum = sum.Add(peaks[k]);
                    peaks[j / Fanout] = sum;
                }
                Append(peaks.AsSpan(0, (n + Fanout - 1) / Fanout));
            }
        }

        token.ThrowIfCancellationRequested();
        if (end != _end) throw new InvalidDataException("Incomplete waveform pyramid.");
        LoadOverview(token);
        pcm.Seal(_end);

        void Append(ReadOnlySpan<WaveformBin> values)
        {
            var bytes = MemoryMarshal.AsBytes(values);
            RandomAccess.Write(pcm.File, bytes, end);
            end = checked(end + bytes.Length);
        }
    }

    private void LoadOverview(CancellationToken token) => Read(_levels[^1].Offset, 0, _overview, token);

    private void Read(long offset, long index, Span<WaveformBin> peaks, CancellationToken token)
    {
        _pcm.Io.Yield(token);
        DiskPcm.ReadExactly(_pcm.File, checked(offset + index * BytesPerBin), MemoryMarshal.AsBytes(peaks));
    }

    public WavePeak Peak(long from, long to, bool mono = false)
    {
        from = Math.Clamp(from, 0, _pcm.FrameCount);
        to = Math.Clamp(to, from, _pcm.FrameCount);
        if (from == to) return default;
        if ((from % _width != 0 || (to != _pcm.FrameCount && to % _width != 0)) &&
            _tiles.TryGet(_identity, from, to, mono, out var exact)) return exact;
        var sum = Overview(from, to);
        return mono ? sum.Mono : sum.Stereo;
    }

    private WaveformBin Overview(long from, long to)
    {
        var sum = default(WaveformBin);
        for (var i = from / _width; i <= (to - 1) / _width; i++) sum = sum.Add(_overview[i]);
        return sum;
    }

    // At sample zoom, an aligned page replaces up to 256 independent queue
    // requests. The overview remains visible while the exact page is pending.
    public void ReadFrames(long start, Span<WavePeak> peaks, bool mono)
    {
        if (start < 0 || start > _pcm.FrameCount - peaks.Length) throw new ArgumentOutOfRangeException(nameof(start));
        while (!peaks.IsEmpty)
        {
            var first = start - start % Base;
            var offset = (int)(start - first);
            var count = Math.Min(peaks.Length, Base - offset);
            var page = _tiles.GetPage(_identity, first, Math.Min(Base, _pcm.FrameCount - first), mono);
            if (page is null)
            {
                var preview = _overview[first / _width];
                peaks[..count].Fill(mono ? preview.Mono : preview.Stereo);
            }
            else page.AsSpan(offset, count).CopyTo(peaks);
            peaks = peaks[count..];
            start += count;
        }
    }

    internal WavePeak[] MeasurePage(long from, long to, bool mono, WaveformReadWindow window)
    {
        var samples = window.Read(_identity, _pcm, from, to);
        var channels = _pcm.Format.Channels;
        var page = new WavePeak[to - from];
        for (var i = 0; i < page.Length; i++)
            page[i] = WaveformBin.Measure(samples.Slice(i * channels, channels), channels, mono);
        return page;
    }

    internal WavePeak Measure(long from, long to, bool mono, WaveformReadWindow window)
    {
        // Adjacent zoomed-in columns usually overlap by one frame. Serve them
        // from a single sequential read; wide columns still use the pyramid.
        if (to - from <= Base * 8)
            return WaveformBin.Measure(window.Read(_identity, _pcm, from, to), _pcm.Format.Channels, mono);

        return MeasureExact(from, to, mono, default);
    }

    // Preparation workers must never consume the UI's approximate overview
    // or share its mutable read window. Read PCM only at partial bin edges.
    public WavePeak MeasureExact(long from, long to, bool mono, CancellationToken token)
    {
        Span<float> samples = stackalloc float[Base * 2];
        Span<WaveformBin> peaks = stackalloc WaveformBin[Fanout];
        var sum = default(WaveformBin);
        while (from < to)
        {
            token.ThrowIfCancellationRequested();

            // Whole overview bins are already resident, including the final
            // short bin when the clip runs to the end of its source.
            if (from % _width == 0 && (to - from >= _width || to == _pcm.FrameCount))
            {
                var end = to == _pcm.FrameCount ? to : to - to % _width;
                sum = sum.Add(Overview(from, end));
                from = end;
                continue;
            }

            if (from % Base != 0 || to - from < Base)
            {
                var n = (int)Math.Min(to - from, Base - from % Base);
                var block = samples[..(n * _pcm.Format.Channels)];
                _pcm.Read(from, block, token);
                sum = sum.Add(WaveformBin.Scan(block, _pcm.Format.Channels));
                from += n;
                continue;
            }
            var level = _levels.Count - 1;
            while (level > 0 && (_levels[level].Width > to - from || from % _levels[level].Width != 0)) level--;
            var (offset, width) = _levels[level];
            var index = from / width;
            var count = (int)Math.Min((to - from) / width, Fanout - index % Fanout);
            Read(offset, index, peaks[..count], token);
            for (var i = 0; i < count; i++) sum = sum.Add(peaks[i]);
            from += count * width;
        }
        return mono ? sum.Mono : sum.Stereo;
    }
}

// One worker-local buffer per tile queue. The identity never keeps a closed
// source alive. Invalidate before reading so a failed read cannot poison hits.
internal sealed class WaveformReadWindow
{
    private const int Frames = 8192;
    private readonly float[] _samples = new float[Frames * 2];
    private WeakReference<DiskWaveform>? _owner;
    private long _start, _end;

    public ReadOnlySpan<float> Read(WeakReference<DiskWaveform> owner, DiskPcm pcm, long from, long to)
    {
        var channels = pcm.Format.Channels;
        if (_owner != owner || from < _start || to > _end)
        {
            _owner = null;
            _start = from;
            var frames = (int)Math.Min(Frames, pcm.FrameCount - from);
            pcm.Read(from, _samples.AsSpan(0, frames * channels));
            _end = from + frames;
            _owner = owner;
        }
        return _samples.AsSpan((int)(from - _start) * channels, (int)(to - from) * channels);
    }
}

// One shared, bounded queue of visible column requests. UI polling coalesces
// completions; no dispatcher event per pixel and no I/O under the queue lock.
internal sealed class WaveformTiles
{
    private readonly record struct Column(WeakReference<DiskWaveform> Waveform, long From, long To, bool Mono, bool Page = false);
    private readonly Dictionary<Column, WavePeak> _ready = [];
    private readonly Dictionary<Column, WavePeak[]> _pages = [];
    private int _cachedPeaks;
    private readonly Queue<Column> _order = [];
    private readonly Queue<Column> _pending = [];
    private readonly HashSet<Column> _queued = [];
    private readonly WaveformReadWindow _window = new();
    private int _revision;
    private bool _running;
    public int Revision => Volatile.Read(ref _revision);

    public void DiscardPending()
    {
        lock (_pending)
            while (_pending.TryDequeue(out var column)) _queued.Remove(column);
    }

    public bool TryGet(WeakReference<DiskWaveform> waveform, long from, long to, bool mono, out WavePeak value)
    {
        var column = new Column(waveform, from, to, mono);
        lock (_pending)
        {
            if (_ready.TryGetValue(column, out value)) return true;
            Queue(column);
            return false;
        }
    }

    public WavePeak[]? GetPage(WeakReference<DiskWaveform> waveform, long first, long count, bool mono)
    {
        var column = new Column(waveform, first, first + count, mono, true);
        lock (_pending)
        {
            if (_pages.TryGetValue(column, out var page)) return page;
            Queue(column);
            return null;
        }
    }

    private void Queue(Column column)
    {
        if (_pending.Count < 8192 && _queued.Add(column)) _pending.Enqueue(column);
        if (_running) return;
        _running = true;
        _ = Task.Run(Drain);
    }

    private void Drain()
    {
        while (true)
        {
            Column column;
            lock (_pending)
            {
                if (!_pending.TryDequeue(out column)) { _running = false; return; }
            }
            WavePeak peak = default;
            WavePeak[]? page = null;
            if (!column.Waveform.TryGetTarget(out var waveform))
            {
                lock (_pending) _queued.Remove(column);
                continue;
            }
            try
            {
                if (column.Page) page = waveform.MeasurePage(column.From, column.To, column.Mono, _window);
                else peak = waveform.Measure(column.From, column.To, column.Mono, _window);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                lock (_pending) _queued.Remove(column);
                continue;
            }
            lock (_pending)
            {
                _queued.Remove(column);
                _cachedPeaks += page?.Length ?? 1;
                while (_cachedPeaks > 65536)
                {
                    var old = _order.Dequeue();
                    if (old.Page) { _cachedPeaks -= _pages[old].Length; _pages.Remove(old); }
                    else { _cachedPeaks--; _ready.Remove(old); }
                }
                if (page is null) _ready[column] = peak;
                else _pages[column] = page;
                _order.Enqueue(column);
                Interlocked.Increment(ref _revision);
            }
        }
    }
}
