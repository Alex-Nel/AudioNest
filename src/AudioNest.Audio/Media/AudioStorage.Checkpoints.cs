using System.Diagnostics;
using System.Runtime.InteropServices;
using AudioNest.Hardware;
using Microsoft.Win32.SafeHandles;

namespace AudioNest.Audio;

public readonly record struct CheckpointMetrics(long Count, long RamBytes, long DiskBytes,
    long Hits, long Misses, long Evictions, double SkippedSeconds);

public sealed partial class AudioStorage
{
    // Charge the physical allocation once, including while old graphs or detached
    // jobs still hold leases. Multiple windows share the optional storage ceilings.
    private static long _totalCheckpointRam, _totalCheckpointDisk;
    private long _checkpointRam, _checkpointDisk, _checkpointCount;
    private long _checkpointHits, _checkpointMisses, _checkpointEvictions, _skippedTicks;

    public CheckpointMetrics Checkpoints => new(Interlocked.Read(ref _checkpointCount),
        Interlocked.Read(ref _checkpointRam), Interlocked.Read(ref _checkpointDisk),
        Interlocked.Read(ref _checkpointHits), Interlocked.Read(ref _checkpointMisses),
        Interlocked.Read(ref _checkpointEvictions), Interlocked.Read(ref _skippedTicks) / (double)Stopwatch.Frequency);

    public void RecordCheckpointLookup(long? skippedTicks)
    {
        if (skippedTicks is not { } ticks) Interlocked.Increment(ref _checkpointMisses);
        else
        {
            Interlocked.Increment(ref _checkpointHits);
            Interlocked.Add(ref _skippedTicks, ticks);
        }
    }

    public void RecordCheckpointEvictions(int count) => Interlocked.Add(ref _checkpointEvictions, count);

    // Private processing buffers are never timeline assets. Avoid building or
    // storing a waveform pyramid for PCM that only the offline reader will see.
    internal sealed class NoWaveform : IWaveform
    {
        public static readonly NoWaveform Instance = new();
        public WavePeak Peak(long from, long to, bool mono) => throw new InvalidOperationException("Private effect audio.");
    }

    private static bool Claim(ref long used, long bytes, long limit)
    {
        if (Interlocked.Add(ref used, bytes) <= limit) return true;
        Interlocked.Add(ref used, -bytes);
        return false;
    }

    /// <summary>Snapshot a private stereo spool without changing it or acquiring any playback resources.</summary>
    public AudioBuffer? TryCheckpoint(AudioSpool spool, CancellationToken token, out bool atCapacity)
    {
        const long diskCap = 512L * MiB;
        atCapacity = false;
        var format = spool.Format;
        if (format.Channels != 2) throw new ArgumentException("Expected a stereo processing spool.", nameof(spool));
        var frames = spool.FrameCount;
        if (frames <= 0 || frames > diskCap / ProjectPcm.BytesPerFrame) return null;
        var bytes = frames * ProjectPcm.BytesPerFrame;
        token.ThrowIfCancellationRequested();

        // Leave headroom for completing the working spool. Never spill a small
        // synchronous edit to disk just because the optional RAM pool is full.
        if (bytes <= AssetLimit)
        {
            if (bytes * 2 > Budget || bytes > 24L * MiB) return null;
            if (ResidentBytes + 2 * bytes > Budget || !Claim(ref _totalCheckpointRam, bytes, 24L * MiB))
            {
                atCapacity = true;
                return null;
            }
            if (!Reserve(bytes))
            {
                Interlocked.Add(ref _totalCheckpointRam, -bytes);
                return null;
            }
            Interlocked.Add(ref _checkpointRam, bytes);
            Interlocked.Increment(ref _checkpointCount);
            void Release()
            {
                Return(bytes);
                Interlocked.Add(ref _totalCheckpointRam, -bytes);
                Interlocked.Add(ref _checkpointRam, -bytes);
                Interlocked.Decrement(ref _checkpointCount);
            }
            try
            {
                var samples = new float[checked((int)(frames * 2))];
                spool.Read(0, samples, token);
                return new AudioBuffer(new MemoryAudioSource(new(format, samples)), NoWaveform.Instance, Release, this);
            }
            catch (IOException) { Release(); return null; }
            catch { Release(); throw; }
        }

        var size = bytes + DiskPcm.HeaderBytes;
        var limit = Math.Min(diskCap, (Cache?.LimitBytes ?? AudioCache.DefaultLimit) / 10);
        if (size > limit) return null;
        if (!Claim(ref _totalCheckpointDisk, size, limit))
        {
            atCapacity = true;
            return null;
        }
        SafeFileHandle? file = null;
        var transferred = false;
        Interlocked.Add(ref _checkpointDisk, size);
        Interlocked.Increment(ref _checkpointCount);
        void ReleaseDisk()
        {
            file?.Dispose();
            Interlocked.Add(ref _totalCheckpointDisk, -size);
            Interlocked.Add(ref _checkpointDisk, -size);
            Interlocked.Decrement(ref _checkpointCount);
        }

        try
        {
            // Reserve headroom for required media across all editing windows.
            // An optional write must never trigger decoded-media reclamation.
            AudioDiskSpace.Require(_directory.Value, Interlocked.Read(ref _totalCheckpointDisk) * 10, "effect checkpoints");
            file = CreateFile(null);
            using var rental = new OfflineScratch(32768);
            var scratch = rental.Samples;
            for (long at = 0; at < frames; at += scratch.Length / 2)
            {
                var block = scratch[..((int)Math.Min(frames - at, scratch.Length / 2) * 2)];
                spool.Read(at, block, token);
                Io.Yield(token);
                RandomAccess.Write(file, MemoryMarshal.AsBytes(block), DiskPcm.HeaderBytes + at * ProjectPcm.BytesPerFrame);
            }
            var disk = new DiskPcm(file, format, frames, Io);
            var result = new AudioBuffer(disk, NoWaveform.Instance, ReleaseDisk, this);
            transferred = true;
            return result;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        finally { if (!transferred) ReleaseDisk(); }
    }
}
