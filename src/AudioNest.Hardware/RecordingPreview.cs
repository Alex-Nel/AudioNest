namespace AudioNest.Hardware;

/// <summary>Minimum and maximum amplitudes of a short recording interval.</summary>
public readonly record struct RecordingPeak(float Minimum, float Maximum);

/// <summary>UI-owned copy of published recording peaks and the current frame count.</summary>
public sealed record RecordingSnapshot(long Frames, int SampleRate, int FramesPerPeak, RecordingPeak[] Peaks);

/// <summary>Single audio-thread producer, UI snapshots. Fixed-size envelope storage; no raw PCM retained.</summary>
public sealed class RecordingPreview
{
    private readonly RecordingPeak[] _peaks = new RecordingPeak[40 * 600];
    private readonly int _channels;
    private int _published;
    private int _partialFrames;
    private float _min;
    private float _max;
    private long _frames;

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
            
            if (_published < _peaks.Length)
            {
                _peaks[_published] = new RecordingPeak(_min, _max);
                // Publish the slot only after both extrema are written.
                Volatile.Write(ref _published, _published + 1);
            }

            // Even after the bounded cache fills, keep counting recorded frames.
            _partialFrames = 0;
            _min = _max = 0;
        }

        Interlocked.Add(ref _frames, samples.Length / _channels);
    }

    // The UI copies only published, immutable slots; partial peaks stay on the producer thread.
    /// <summary>Copy complete peak windows for the UI without exposing the producer's current window.</summary>
    public RecordingSnapshot Snapshot()
    {
        var count = Volatile.Read(ref _published);
        return new(Frames, SampleRate, FramesPerPeak, _peaks.AsSpan(0, count).ToArray());
    }
}
