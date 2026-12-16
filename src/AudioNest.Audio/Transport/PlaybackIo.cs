namespace AudioNest.Audio;

// Cooperative priority between workers sharing an editor's cache. Never
// entered by the device callback. A stalled drive must not starve offline jobs.
internal sealed class PlaybackIo
{
    private readonly object _gate = new();
    private int _fills;

    public void BeginFill() => Interlocked.Increment(ref _fills);

    public void EndFill()
    {
        if (Interlocked.Decrement(ref _fills) == 0)
            lock (_gate) Monitor.PulseAll(_gate);
    }

    public void Yield(CancellationToken token = default)
    {
        if (Volatile.Read(ref _fills) == 0) return;
        token.ThrowIfCancellationRequested();
        lock (_gate)
            if (Volatile.Read(ref _fills) != 0) Monitor.Wait(_gate, 5);
        token.ThrowIfCancellationRequested();
    }
}

// Worker-only feedback. Track the time to replenish all voices, not the
// latency of one page. Decay slowly so isolated stalls don't cause oscillation.
internal sealed class BufferTarget
{
    private int _milliseconds = 1000;
    public int Frames(int rate) => (int)((long)rate * _milliseconds / 1000);

    public void Observe(TimeSpan fill, bool underrun)
    {
        var needed = (int)Math.Clamp(fill.TotalMilliseconds * 4, 1000, 4000);
        if (underrun) needed = Math.Max(needed, Math.Min(4000, _milliseconds * 2));
        _milliseconds = Math.Max(needed, _milliseconds - 125);
    }
}
