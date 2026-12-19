using AudioNest.Hardware;

namespace AudioNest.Audio;

public readonly record struct WavePeak(float Minimum, float Maximum);

public interface IWaveformProvider
{
    int WaveformRevision => 0;
    void DiscardPendingColumns() { }
    IWaveform GetWaveform(Guid assetId, PcmFormat format);
}

/// <summary>Display-only source extrema. Queries from the UI must never perform disk I/O.</summary>
public interface IWaveform
{
    WavePeak Peak(long from, long to, bool mono = false);

    void ReadFrames(long start, Span<WavePeak> peaks, bool mono)
    {
        for (var i = 0; i < peaks.Length; i++) peaks[i] = Peak(start + i, start + i + 1, mono);
    }
}

// Only source-bound, exact extrema can drive DSP. Display peaks may be
// approximate while a tile loads, and custom waveforms need not represent PCM.
internal interface IExactWaveform : IWaveform
{
    IAudioSource Source { get; }
    WavePeak MeasureExact(long from, long to, bool mono, CancellationToken token);
}

/// <summary>Exact edge samples plus cached 256-frame extrema, including mono phase cancellation.</summary>
internal sealed class WaveformCache : IExactWaveform
{
    private const int PeakFrames = WaveformBin.Frames;
    private readonly MemoryAudioSource _source;
    private readonly WavePeak[] _peaks;
    private readonly WavePeak[] _monoPeaks;
    public IAudioSource Source => _source;

    public WaveformCache(MemoryAudioSource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _source = source;
        _peaks = new WavePeak[(source.FrameCount + PeakFrames - 1) / PeakFrames];

        // A mono source has the same extrema in both display modes.
        var channels = source.Format.Channels;
        _monoPeaks = channels == 1 ? _peaks : new WavePeak[_peaks.Length];

        for (var i = 0; i < _peaks.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = (long)i * PeakFrames;
            var end = Math.Min(source.FrameCount, start + PeakFrames);
            var samples = source.Range(start, (int)(end - start) * channels);
            var bin = WaveformBin.Scan(samples, channels);
            _peaks[i] = bin.Stereo;
            if (channels == 2) _monoPeaks[i] = bin.Mono;
        }
    }

    public WavePeak Peak(long from, long to, bool mono = false) => MeasureExact(from, to, mono, default);

    public WavePeak MeasureExact(long from, long to, bool mono, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        from = Math.Clamp(from, 0, _source.FrameCount);
        to = Math.Clamp(to, from, _source.FrameCount);

        // ReadFrames requests one frame per column at sample zoom.
        if (to - from == 1) return Scan(from, to, mono);

        var min = 0f;
        var max = 0f;
        var peaks = mono ? _monoPeaks : _peaks;
        while (from < to)
        {
            // Check once per 1,024 bins during long, cancellable analyses.
            if (from % (PeakFrames * 1024) == 0) token.ThrowIfCancellationRequested();
            var end = Math.Min(to, (from / PeakFrames + 1) * PeakFrames);
            var complete = end - from == PeakFrames || (end == _source.FrameCount && from % PeakFrames == 0);
            var peak = complete ? peaks[from / PeakFrames] : Scan(from, end, mono);
            min = Math.Min(min, peak.Minimum);
            max = Math.Max(max, peak.Maximum);
            from = end;
        }
        return new(min, max);
    }

    private WavePeak Scan(long from, long to, bool mono)
    {
        var channels = _source.Format.Channels;
        var samples = _source.Range(from, (int)(to - from) * channels);
        return WaveformBin.Measure(samples, channels, mono);
    }
}
