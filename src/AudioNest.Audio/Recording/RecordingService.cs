using AudioNest.Hardware;

namespace AudioNest.Audio;

public enum RecordingStatus { Idle, Recording, Finalizing }
public sealed record RecordingTake(string Path, Guid TrackId, long Start, PcmFormat Format, string ClipName);
public readonly record struct RecordingState(RecordingStatus Status, RecordingTake? Take);

public interface IRecordingService
{
    RecordingState State { get; }
    bool ShouldStop { get; }
    long FrameLimit { get; }
    void Start(string directory, Guid trackId, PcmFormat format, string? deviceId);
    Task<RecordingTake> StopAsync();
    RecordingSnapshot? Snapshot();
    float ReadInputPeak();
}

/// <summary>Owns a capture from device open through file finalization. The caller owns the finished media.</summary>
internal sealed class RecordingService(IAudioCaptureFactory capture, IAudioTransport transport, EngineLifetime lifetime)
    : IRecordingService, IDisposable
{
    private IAudioRecording? _recording;
    private WriterMetrics _lastWriter;
    internal bool HasLastTake { get; private set; }
    internal WriterMetrics Writer => _recording?.Writer ?? _lastWriter;

    public RecordingState State => lifetime.Recording;
    public bool ShouldStop => _recording?.ShouldStop == true;
    public long FrameLimit => _recording?.FrameLimit ?? long.MaxValue;
    public RecordingSnapshot? Snapshot() => _recording?.Preview.Snapshot();
    public float ReadInputPeak() => _recording?.InputMeter.ReadAndReset() ?? 0;

    public void Start(string directory, Guid trackId, PcmFormat format, string? deviceId)
    {
        lifetime.EnsureIdle();
        format.Validate();
        transport.Pause();
        Directory.CreateDirectory(directory);
        // Takes started in the same second need unique files even when their clip names match.
        var clipName = FormattableString.Invariant($"Take-{DateTime.Now:yyyyMMdd-HHmmss}");
        var path = Path.Combine(directory, $"{clipName}-{Guid.NewGuid():N}.wav");
        var take = new RecordingTake(path, trackId, transport.Position, format, clipName);
        _recording = capture.StartRecording(format, path, deviceId);
        lifetime.Recording = new(RecordingStatus.Recording, take);
    }

    public async Task<RecordingTake> StopAsync()
    {
        lifetime.EnsureOpen();
        if (State.Status != RecordingStatus.Recording || State.Take is not { } take || _recording is not { } recording)
            throw new InvalidOperationException("No active recording.");
        lifetime.Recording = new(RecordingStatus.Finalizing, take);
        var completed = false;
        try
        {
            await Task.Run(recording.Stop);
            completed = true;
            return take;
        }
        finally
        {
            // Keep the final fault visible after automatic stop.
            var writer = recording.Writer;
            HasLastTake = true;
            _lastWriter = new(0, writer.DroppedFrames + (completed ? 0 : writer.PendingFrames),
                writer.Failed || !completed);
            lifetime.Recording = default;
            _recording = null;
            recording.Dispose();
        }
    }

    public void Dispose()
    {
        if (State.Status == RecordingStatus.Finalizing) return; // StopAsync owns the final release.
        var recording = _recording;
        _recording = null;
        lifetime.Recording = default;
        recording?.Dispose();
    }
}
