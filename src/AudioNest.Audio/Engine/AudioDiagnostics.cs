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
    long Exports, double ExportSeconds, double ExportAudioSeconds);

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

    public bool TimingEnabled
    {
        get => _transport.TimeCallbacks;
        set => _transport.TimeCallbacks = value;
    }

    private long _plans, _planTicks, _exports, _exportTicks, _exportAudioTicks;

    internal void PlanBuilt(long start)
    {
        Interlocked.Add(ref _planTicks, Stopwatch.GetTimestamp() - start);
        Interlocked.Increment(ref _plans);
    }

    internal void Exported(long start, RenderPlan plan)
    {
        Interlocked.Add(ref _exportTicks, Stopwatch.GetTimestamp() - start);
        Interlocked.Add(ref _exportAudioTicks, (long)(plan.Duration * (double)Stopwatch.Frequency / plan.Format.SampleRate));
        Interlocked.Increment(ref _exports);
    }

    public AudioMetrics Snapshot()
    {
        static long Read(ref long value) => Volatile.Read(ref value);
        static double Seconds(ref long ticks) => Read(ref ticks) / (double)Stopwatch.Frequency;

        var cache = _storage.Cache;
        var state = _transport.State;
        var reader = _transport.Reader;

        return new AudioMetrics(
            Rate: state.SampleRate,
            Channels: _transport.OutputChannels,
            DiskVoices: _transport.CurrentPlan?.DiskVoices.Length ?? 0,
            BufferedFrames: reader?.Buffered(state.Position) ?? 0,
            PoolBytes: reader?.PoolBytes ?? 0,
            ReadFailed: state.ReadError is not null,

            ResidentBytes: _storage.ResidentBytes,
            BudgetBytes: _storage.Budget,
            LiveBuffers: Read(ref _storage.LiveBuffers),
            Leases: Read(ref _storage.Leases),
            Writer: _recording.Writer,

            Underruns: state.Underruns,
            Pages: Read(ref _transport.Pages),
            ReadBytes: Read(ref _transport.ReadBytes),
            Callbacks: Read(ref _transport.Callbacks),
            LateCallbacks: Read(ref _transport.LateCallbacks),
            CallbackSeconds: Seconds(ref _transport.CallbackTicks),
            DeviceSeconds: Seconds(ref _transport.DeviceTicks),

            Hits: cache?.Hits ?? 0,
            Misses: cache?.Misses ?? 0,
            Evictions: cache?.Evictions ?? 0,
            Plans: Read(ref _plans),
            PlanSeconds: Seconds(ref _planTicks),
            Bakes: Read(ref _storage.Bakes),
            Reuses: Read(ref _storage.Reuses),
            BakeFailures: Read(ref _storage.BakeFailures),
            BakeSeconds: Seconds(ref _storage.BakeTicks),
            Exports: Read(ref _exports),
            ExportSeconds: Seconds(ref _exportTicks),
            ExportAudioSeconds: Seconds(ref _exportAudioTicks));
    }
}
