using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>Playback position and running state exposed to the UI without a timer-owned clock.</summary>
public interface ITransportClock
{
    long Position { get; }
    bool IsPlaying { get; }
}

public readonly record struct TransportState(long Position, long Duration, int SampleRate, bool IsPlaying, bool WaitingForAudio);

public interface IAudioTransport : ITransportClock
{
    TransportState State { get; }
    void Play();
    void Pause();
    void Stop();
    void Seek(long frame);
    float ReadOutputPeak();
}

/// <summary>
/// Device-frame-driven transport, independent of UI timers. Controls are serialized
/// on the control thread; Stop must quiesce the device before changing callback state.
/// </summary>
public sealed class AudioTransport(IAudioOutputFactory backend) : IAudioTransport, IDisposable
{
    internal EngineLifetime Lifetime { get; } = new();
    private IAudioOutput? _output;
    private float[]? _stereoScratch;
    private int OutputChannels => _stereoScratch is null ? 2 : 1;
    private RenderPlan? _plan;
    private RenderPlan? _renderedPlan;
    private long _position;
    private int _playing;
    private bool _waitingForAudio;
    public string? OutputDeviceId { get; private set; }
    public long Position => Interlocked.Read(ref _position);
    public bool IsPlaying => Volatile.Read(ref _playing) != 0;
    public AudioPeakMeter OutputMeter { get; } = new();
    public float ReadOutputPeak() => OutputMeter.ReadAndReset();
    public TransportState State => new(Position, _plan?.Duration ?? 0, _plan?.Format.SampleRate ?? 0, IsPlaying,
        Volatile.Read(ref _waitingForAudio));

    /// <summary>Replace the playback graph, stopping and disposing the old output device first.</summary>
    public void SetPlan(RenderPlan plan, long? position = null)
    {
        Lifetime.EnsureIdle();
        Pause();
        ReleaseOutput();
        // The edit cursor may be in silent timeline space. Rebuilding after a
        // cut/trim/delete must not silently relocate the next paste or recording.
        if (position.HasValue) Interlocked.Exchange(ref _position, Math.Max(0, position.Value));
        Volatile.Write(ref _plan, plan);
    }

    /// <summary>Publish a freshly prepared same-format graph at the next callback.
    /// Never mutate or render the published graph from the control thread.</summary>
    public void UpdatePlan(RenderPlan plan)
    {
        Lifetime.EnsureIdle();
        // The open device cannot change format during live playback.
        if (_plan is { } current && plan.Format != current.Format)
            throw new ArgumentException("Live plan updates must preserve the output format.", nameof(plan));

        Volatile.Write(ref _plan, plan);
    }

    /// <summary>Start playback, rewinding only when the cursor is already at the end.</summary>
    public void Play()
    {
        Lifetime.EnsurePlayable();
        if (_plan is null || _plan.Duration == 0 || IsPlaying) return;

        if (Position >= _plan.Duration)
        {
            _output?.Stop();
            _plan.Reset();
            Interlocked.Exchange(ref _position, 0);
        }

        _output ??= backend.OpenOutput(_plan.Format with { Channels = OutputChannels }, Render, OutputDeviceId);
        Volatile.Write(ref _playing, 1);

        // If starting the output fails, do not report an active transport.
        try { _output.Start(); }
        catch { Volatile.Write(ref _playing, 0); throw; }
    }

    /// <summary>Quiesce device callbacks and clear the output meter without moving the cursor.</summary>
    public void Pause()
    {
        Lifetime.EnsureOpen();
        Quiesce();
    }

    private void Quiesce()
    {
        Volatile.Write(ref _playing, 0);
        _output?.Stop();
        Volatile.Write(ref _waitingForAudio, false);
        _renderedPlan = null;
        OutputMeter.Clear();
    }

    // A failed native dispose must not leave a half-released device available to Play.
    private void ReleaseOutput()
    {
        var output = _output;
        _output = null;
        output?.Dispose();
    }

    /// <summary>Pause and release the previous device without changing position or opening hardware.</summary>
    public bool SetOutputDevice(string? deviceId, bool mono = false)
    {
        Lifetime.EnsureIdle();
        if (deviceId == OutputDeviceId && mono == (_stereoScratch is not null)) return false;
        Pause();
        ReleaseOutput();
        OutputDeviceId = deviceId;
        _stereoScratch = mono ? new float[AudioMixer.QuantumFrames * 2] : null;
        return true;
    }

    /// <summary>Move the cursor safely, restarting playback if the new position is playable.</summary>
    public void Seek(long frame)
    {
        Lifetime.EnsureIdle();
        var resume = IsPlaying;
        Pause();

        _plan?.Reset();
        Interlocked.Exchange(ref _position, Math.Max(0, frame));
        if (resume && Position < (_plan?.Duration ?? 0)) Play();
    }

    /// <summary>Pause, clear processor state, and rewind to the timeline origin.</summary>
    public void Stop()
    {
        Lifetime.EnsureIdle();
        Pause();
        _plan?.Reset();
        Interlocked.Exchange(ref _position, 0);
    }

    /// <summary>Fill one device callback from a single published plan snapshot.</summary>
    private void Render(Span<float> output)
    {
        // Read one graph reference per callback. A live edit cannot replace it halfway through a block.
        var plan = Volatile.Read(ref _plan);
        if (!IsPlaying || plan is null)
        {
            output.Clear();
            return;
        }

        var position = Position;
        if (position >= plan.Duration)
        {
            output.Clear();
            Volatile.Write(ref _waitingForAudio, false);
            Volatile.Write(ref _playing, 0);
            return;
        }

        var frames = (int)Math.Min(plan.Duration - position, output.Length / OutputChannels);
        if (!plan.TryReserve(position, frames))
        {
            Volatile.Write(ref _waitingForAudio, true);
            output.Clear();
            return;
        }
        bool ready;
        try
        {
            if (!ReferenceEquals(plan, _renderedPlan))
            {
                if (_renderedPlan is { } previous) plan.AdoptStateFrom(previous);
                _renderedPlan = plan;
            }
            ready = _stereoScratch is { } scratch
                ? RenderMono(plan, position, output, scratch)
                : plan.TryRender(position, output[..(frames * 2)]);
            if (_stereoScratch is null) output[(frames * 2)..].Clear();
        }
        finally { plan.Release(position, frames); }
        Volatile.Write(ref _waitingForAudio, !ready);
        if (!ready)
        {
            // Never advance the device clock for unavailable source data.
            output.Clear();
            return;
        }
        OutputMeter.Measure(output);

        // Advance in frames, not interleaved samples, and never beyond the project endpoint.
        var next = position + frames;
        Interlocked.Exchange(ref _position, next);
        if (next >= plan.Duration) Volatile.Write(ref _playing, 0);
    }

    // Fold only the finished mix. Track layout, pan, plugins and effects always run in the project graph.
    private static bool RenderMono(RenderPlan plan, long position, Span<float> output, Span<float> scratch)
    {
        while (!output.IsEmpty && position < plan.Duration)
        {
            var frames = (int)Math.Min(plan.Duration - position, Math.Min(output.Length, scratch.Length / 2));
            if (!plan.TryRender(position, scratch[..(frames * 2)])) return false;
            for (var i = 0; i < frames; i++)
                output[i] = (scratch[2 * i] + scratch[2 * i + 1]) * 0.5f;
            output = output[frames..];
            position += frames;
        }
        output.Clear();
        return true;
    }

    /// <summary>Stop callbacks before disposing the output device.</summary>
    public void Dispose()
    {
        Lifetime.Disposed = true;
        try { Quiesce(); }
        finally
        {
            _plan = null;
            _renderedPlan = null;
            ReleaseOutput();
        }
    }
}
