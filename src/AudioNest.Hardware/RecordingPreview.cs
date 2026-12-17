using System.Collections.Immutable;

namespace AudioNest.Hardware;

/// <summary>Minimum and maximum amplitudes of a short recording interval.</summary>
public readonly record struct RecordingPeak(float Minimum, float Maximum);

public sealed class RecordingPeaks(ImmutableList<RecordingPeak> peaks) : IReadOnlyList<RecordingPeak>
{
    public int Count => peaks.Count;
    public int Length => Count;
    public RecordingPeak this[int index] => peaks[index];
    public IEnumerator<RecordingPeak> GetEnumerator() => peaks.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Immutable, structurally shared UI snapshot. A preview gap does not mean missing recorded PCM.</summary>
public sealed record RecordingSnapshot(long Frames, int SampleRate, int FramesPerPeak, RecordingPeaks Peaks,
    bool PreviewGap = false);

/// <summary>Single audio-thread producer, UI snapshots. Fixed-size envelope storage; no raw PCM retained.</summary>
public sealed class RecordingPreview
{
    private readonly (long Index, RecordingPeak Peak)[] _pending = new (long, RecordingPeak)[8192];
    private readonly ImmutableList<RecordingPeak>.Builder _history = ImmutableList.CreateBuilder<RecordingPeak>();
    private readonly int _channels;
    private long _published, _consumed, _index;
    private int _stride = 1;
    private volatile bool _gap;
    private int _partialFrames;
    private float _min;
    private float _max;
    private long _frames;
    private RecordingSnapshot? _snapshot;

    /// <summary>Prepare a bounded envelope cache at roughly 40 peaks per second.</summary>
    public RecordingPreview(PcmFormat format)
    {
        format.Validate();
        SampleRate = format.SampleRate;
        FramesPerPeak = Math.Max(1, SampleRate / 40);
        _channels = format.Channels;
    }
    public int SampleRate { get; }
    public int FramesPerPeak { get; }
    public long Frames => Interlocked.Read(ref _frames);

    // Producer-only path: accumulate a small envelope instead of allocating/copying PCM per callback.
    /// <summary>Fold incoming interleaved frames into fixed-size peak windows on the audio thread.</summary>
    public void Append(ReadOnlySpan<float> samples)
    {
        for (var frame = 0; frame < samples.Length / _channels; frame++)
        {
            // Measure all channels in each frame, skipping non-finite input.
            for (var channel = 0; channel < _channels; channel++)
            {
                var sample = samples[frame * _channels + channel];
                if (!float.IsFinite(sample)) continue;
                _min = Math.Min(_min, sample);
                _max = Math.Max(_max, sample);
            }

            if (++_partialFrames < FramesPerPeak) continue;

            if (_published - Volatile.Read(ref _consumed) < _pending.Length)
            {
                _pending[_published % _pending.Length] = (_index, new RecordingPeak(_min, _max));
                Volatile.Write(ref _published, _published + 1);
            }
            else _gap = true;
            _index++;
            _partialFrames = 0;
            _min = _max = 0;
        }

        Interlocked.Add(ref _frames, samples.Length / _channels);
    }

    private static RecordingPeak Merge(RecordingPeak a, RecordingPeak b) =>
        new(Math.Min(a.Minimum, b.Minimum), Math.Max(a.Maximum, b.Maximum));

    // UI consumer. Compact the entire overview only at powers of two. Absolute
    // indices preserve alignment if the preview queue filled while the UI was busy.
    public RecordingSnapshot Snapshot()
    {
        var count = Volatile.Read(ref _published);
        if (_consumed == count && _snapshot is { } last && last.Frames == Frames && last.PreviewGap == _gap)
            return last;
        while (_consumed < count)
        {
            var (index, peak) = _pending[_consumed % _pending.Length];
            Volatile.Write(ref _consumed, _consumed + 1);
            while (index / _stride >= 32768)
            {
                var size = (_history.Count + 1) / 2;
                for (var i = 0; i < size; i++)
                    _history[i] = 2 * i + 1 < _history.Count ? Merge(_history[2 * i], _history[2 * i + 1]) : _history[2 * i];
                _history.RemoveRange(size, _history.Count - size);
                _stride *= 2;
            }
            var slot = (int)(index / _stride);
            while (_history.Count <= slot) _history.Add(default);
            _history[slot] = Merge(_history[slot], peak);
        }
        return _snapshot = new(Frames, SampleRate, FramesPerPeak * _stride, new(_history.ToImmutable()), _gap);
    }
}
