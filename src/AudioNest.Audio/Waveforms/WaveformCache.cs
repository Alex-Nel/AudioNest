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

/// <summary>Exact edge samples plus cached 256-frame extrema, including mono phase cancellation.</summary>
internal sealed class WaveformCache : IWaveform
{
    private const int PeakFrames = 256;
    private readonly MemoryAudioSource _source;
    private readonly WavePeak[] _peaks;
    private readonly WavePeak[] _monoPeaks;

    public WaveformCache(MemoryAudioSource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _source = source;
        _peaks = new WavePeak[(source.FrameCount + PeakFrames - 1) / PeakFrames];
        _monoPeaks = new WavePeak[_peaks.Length];
        for (var i = 0; i < _peaks.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = (long)i * PeakFrames;
            var end = Math.Min(source.FrameCount, start + PeakFrames);
            _peaks[i] = Scan(start, end, false);
            _monoPeaks[i] = Scan(start, end, true);
        }
    }

    public WavePeak Peak(long from, long to, bool mono = false)
    {
        from = Math.Clamp(from, 0, _source.FrameCount);
        to = Math.Clamp(to, from, _source.FrameCount);
        var min = 0f;
        var max = 0f;
        while (from < to)
        {
            var end = Math.Min(to, (from / PeakFrames + 1) * PeakFrames);
            var peak = end - from == PeakFrames ? (mono ? _monoPeaks : _peaks)[from / PeakFrames] : Scan(from, end, mono);
            min = Math.Min(min, peak.Minimum);
            max = Math.Max(max, peak.Maximum);
            from = end;
        }
        return new(min, max);
    }

    private WavePeak Scan(long from, long to, bool mono)
    {
        var samples = _source.Range(from, (int)(to - from) * _source.Format.Channels);
        var fold = mono && _source.Format.Channels == 2;
        var min = 0f;
        var max = 0f;
        for (var i = 0; i < samples.Length; i += fold ? 2 : 1)
        {
            var sample = fold ? samples[i] * 0.5f + samples[i + 1] * 0.5f : samples[i];
            if (!float.IsFinite(sample)) throw new InvalidDataException("Audio contains non-finite samples.");
            min = Math.Min(min, sample);
            max = Math.Max(max, sample);
        }
        return new(min, max);
    }
}
