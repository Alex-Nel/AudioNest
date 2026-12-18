using System.Diagnostics;
using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>Numeric observations only. No paths, exception text, device IDs or project metadata.</summary>
public readonly record struct AudioMetrics(
    int Rate, int Channels, int DiskVoices, long BufferedFrames, long PoolBytes, bool ReadFailed,
    long ResidentBytes, long BudgetBytes, long LiveBuffers, long Leases, WriterMetrics Writer,
    long Underruns, long Pages, long ReadBytes, long Callbacks, long LateCallbacks,
    double CallbackSeconds, double DeviceSeconds, long Hits, long Misses, long Evictions,
    long Plans, double PlanSeconds, long Bakes, long Reuses, long BakeFailures, double BakeSeconds,
    long Exports, double ExportSeconds, double ExportAudioSeconds,
    double ReadSeconds, double ExportRenderSeconds, bool Playing, bool WaitingForAudio, RecordingStatus Capture,
    bool HasLastTake, CheckpointMetrics Checkpoints);

/// <summary>Read on the control thread. Reset by taking a new baseline, never by clearing live producers.</summary>
public sealed class AudioDiagnostics
{
    private readonly AudioTransport _transport;
    private readonly RecordingService _recording;
    private readonly AudioStorage _storage;

    internal AudioDiagnostics(AudioTransport transport, RecordingService recording, AudioStorage storage)
    {
        _transport = transport;
        _recording = recording;
        _storage = storage;
    }

    private bool _manualTiming;
    private int _observers;

    public bool TimingEnabled
    {
        get => _transport.Metrics.TimeCallbacks;
        set
        {
            _manualTiming = value;
            UpdateTiming();
        }
    }

    // Control-thread observers own independent requests. Closing a monitor
    // must not disable a benchmark or restore an obsolete manual setting.
    public IDisposable ObserveTiming()
    {
        _observers++;
        UpdateTiming();
        return new TimingLease(this);
    }

    private void UpdateTiming() => _transport.Metrics.TimeCallbacks = _manualTiming || _observers > 0;

    private sealed class TimingLease(AudioDiagnostics owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner._observers--;
            owner.UpdateTiming();
        }
    }

    public Task<AudioCacheUsage?> InspectCacheAsync() =>
        _storage.Cache is { } cache ? Task.Run<AudioCacheUsage?>(() => cache.Inspect()) : Task.FromResult<AudioCacheUsage?>(null);

    private long _plans, _planTicks;
    private readonly object _exportGate = new();
    private long _exports, _exportTicks, _renderTicks;
    private double _exportAudioSeconds;

    internal void PlanBuilt(long start)
    {
        Interlocked.Add(ref _planTicks, Stopwatch.GetTimestamp() - start);
        Interlocked.Increment(ref _plans);
    }

    internal void Exported(long start, long renderStart, RenderPlan plan)
    {
        var end = Stopwatch.GetTimestamp();
        // Keep count, speed and stage times on the same side of a reset. Only
        // completed offline exports and control-thread snapshots use this gate.
        lock (_exportGate)
        {
            _exportTicks += end - start;
            _renderTicks += end - renderStart;
            _exportAudioSeconds += plan.Duration / (double)plan.Format.SampleRate;
            _exports++;
        }
    }

    public AudioMetrics Snapshot()
    {
        static long Read(ref long value) => Volatile.Read(ref value);
        static double Seconds(ref long ticks) => Read(ref ticks) / (double)Stopwatch.Frequency;

        var cache = _storage.Cache;
        var state = _transport.State;
        var reader = _transport.Reader;
        var playback = _transport.Metrics;
        long exports, exportTicks, renderTicks;
        double audioSeconds;
        lock (_exportGate)
        {
            exports = _exports;
            exportTicks = _exportTicks;
            renderTicks = _renderTicks;
            audioSeconds = _exportAudioSeconds;
        }

        return new AudioMetrics(
            Rate: state.SampleRate,
            Channels: _transport.OutputChannels,
            DiskVoices: _transport.CurrentPlan?.DiskVoices.Length ?? 0,
            BufferedFrames: reader?.Buffered(state.Position) ?? 0,
            PoolBytes: playback.PoolBytes,
            ReadFailed: state.ReadError is not null,

            ResidentBytes: _storage.ResidentBytes,
            BudgetBytes: _storage.Budget,
            LiveBuffers: Read(ref _storage.LiveBuffers),
            Leases: Read(ref _storage.Leases),
            Writer: _recording.Writer,

            Underruns: state.Underruns,
            Pages: playback.Pages,
            ReadBytes: playback.ReadBytes,
            Callbacks: playback.Callbacks,
            LateCallbacks: playback.Late,
            CallbackSeconds: playback.CallbackSeconds,
            DeviceSeconds: playback.DeviceSeconds,

            Hits: cache?.Hits ?? 0,
            Misses: cache?.Misses ?? 0,
            Evictions: cache?.Evictions ?? 0,
            Plans: Read(ref _plans),
            PlanSeconds: Seconds(ref _planTicks),
            Bakes: Read(ref _storage.Bakes),
            Reuses: Read(ref _storage.Reuses),
            BakeFailures: Read(ref _storage.BakeFailures),
            BakeSeconds: Seconds(ref _storage.BakeTicks),
            Exports: exports,
            ExportSeconds: exportTicks / (double)Stopwatch.Frequency,
            ExportAudioSeconds: audioSeconds,
            ReadSeconds: playback.ReadSeconds,
            ExportRenderSeconds: renderTicks / (double)Stopwatch.Frequency,
            Playing: state.IsPlaying,
            WaitingForAudio: state.WaitingForAudio,
            Capture: _recording.State.Status,
            HasLastTake: _recording.HasLastTake,
            Checkpoints: _storage.Checkpoints);
    }
}
