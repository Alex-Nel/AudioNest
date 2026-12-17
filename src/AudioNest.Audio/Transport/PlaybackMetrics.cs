using System.Diagnostics;

namespace AudioNest.Audio;

// One transport owns these counters across plan changes and reader generations.
// Only the device writes callback totals. Read-ahead workers are serialized.
internal sealed class PlaybackMetrics
{
    public volatile bool TimeCallbacks;
    private long _callbacks, _late, _callbackTicks;
    private double _deviceSeconds;
    private long _pages, _bytes, _readTicks, _poolBytes;

    public long Callbacks => Volatile.Read(ref _callbacks);
    public long Late => Volatile.Read(ref _late);
    public double CallbackSeconds => Volatile.Read(ref _callbackTicks) / (double)Stopwatch.Frequency;
    public double DeviceSeconds => Volatile.Read(ref _deviceSeconds);
    public long Pages => Volatile.Read(ref _pages);
    public long ReadBytes => Volatile.Read(ref _bytes);
    public double ReadSeconds => Volatile.Read(ref _readTicks) / (double)Stopwatch.Frequency;
    public long PoolBytes => Volatile.Read(ref _poolBytes);

    public void Rendered(long start, int frames, int rate)
    {
        var ticks = Stopwatch.GetTimestamp() - start;
        // Fractional stopwatch ticks matter for small blocks at high sample rates.
        var budget = frames / (double)rate;
        Volatile.Write(ref _callbackTicks, _callbackTicks + ticks);
        Volatile.Write(ref _deviceSeconds, _deviceSeconds + budget);
        if (ticks > budget * Stopwatch.Frequency) Volatile.Write(ref _late, _late + 1);
        Volatile.Write(ref _callbacks, _callbacks + 1);
    }

    public void PageRead(long start, int bytes)
    {
        var ticks = Stopwatch.GetTimestamp() - start;
        Volatile.Write(ref _readTicks, _readTicks + ticks);
        Volatile.Write(ref _bytes, _bytes + bytes);
        Volatile.Write(ref _pages, _pages + 1);
    }

    public void SetPoolBytes(long bytes) => Volatile.Write(ref _poolBytes, bytes);
}
