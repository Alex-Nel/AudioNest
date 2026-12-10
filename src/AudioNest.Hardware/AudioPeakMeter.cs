namespace AudioNest.Hardware;

/// <summary>Lock-free peak handoff from an audio callback to a UI reader. No samples are retained.</summary>
public sealed class AudioPeakMeter
{
    private float _peak;

    /// <summary>Publish the largest finite absolute sample in an audio callback block.</summary>
    public void Measure(ReadOnlySpan<float> samples)
    {
        var peak = 0f;
        
        // Ignore invalid samples rather than letting NaN poison the UI meter.
        foreach (var sample in samples)
            if (float.IsFinite(sample)) peak = Math.Max(peak, Math.Abs(sample));

        var observed = Volatile.Read(ref _peak);

        // Retry if a UI reset races this callback; retain the maximum seen since the last read.
        while (peak > observed)
        {
            var previous = Interlocked.CompareExchange(ref _peak, peak, observed);
            if (previous == observed) break;
            observed = previous;
        }
    }

    /// <summary>Consume the accumulated callback peak and begin a new measurement interval.</summary>
    public float ReadAndReset() => Interlocked.Exchange(ref _peak, 0);

    /// <summary>Discard the accumulated peak when monitoring stops.</summary>
    public void Clear() => Interlocked.Exchange(ref _peak, 0);
}
