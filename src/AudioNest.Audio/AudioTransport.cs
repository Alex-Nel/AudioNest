using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>Playback position and running state exposed to the UI without a timer-owned clock.</summary>
public interface ITransportClock
{
    long Position { get; }
    bool IsPlaying { get; }
}

/// <summary>
/// Device-frame-driven transport, independent of UI timers. Controls are serialized
/// on the control thread; Stop must quiesce the device before changing callback state.
/// </summary>
public sealed class AudioTransport(IAudioBackend backend) : ITransportClock, IDisposable
{
    private IAudioOutput? _output;
    private RenderPlan? _plan;
    private RenderPlan? _renderedPlan;
    private long _position;
    private int _playing;
    public string? OutputDeviceId { get; private set; }
    public long Position => Interlocked.Read(ref _position);
    public bool IsPlaying => Volatile.Read(ref _playing) != 0;
    public AudioPeakMeter OutputMeter { get; } = new();

    /// <summary>Replace the playback graph, stopping and disposing the old output device first.</summary>
    public void SetPlan(RenderPlan plan)
    {
        Pause();
        _output?.Dispose();
        _output = null;
        Volatile.Write(ref _plan, plan);

        // The edit cursor may be in silent timeline space. Rebuilding after a
        // cut/trim/delete must not silently relocate the next paste or recording.
    }

    /// <summary>Publish a freshly prepared same-format graph at the next callback.
    /// Never mutate or render the published graph from the control thread.</summary>
    public void UpdatePlan(RenderPlan plan)
    {
        // The open device cannot change format during live playback.
        if (_plan is { } current && plan.Format != current.Format)
            throw new ArgumentException("Live plan updates must preserve the output format.", nameof(plan));

        Volatile.Write(ref _plan, plan);
    }

    /// <summary>Start playback, rewinding only when the cursor is already at the end.</summary>
    public void Play()
    {
        if (_plan is null || _plan.Duration == 0 || IsPlaying) return;

        if (Position >= _plan.Duration)
        {
            _output?.Stop();
            _plan.Reset();
            Interlocked.Exchange(ref _position, 0);
        }

        _output ??= backend.OpenOutput(_plan.Format, Render, OutputDeviceId);
        Volatile.Write(ref _playing, 1);

        // If starting the output fails, do not report an active transport.
        try { _output.Start(); }
        catch { Volatile.Write(ref _playing, 0); throw; }
    }

    /// <summary>Quiesce device callbacks and clear the output meter without moving the cursor.</summary>
    public void Pause()
    {
        Volatile.Write(ref _playing, 0);
        _output?.Stop();
        _renderedPlan = null;
        OutputMeter.Clear();
    }

    /// <summary>Pause and release the previous device without changing position or opening hardware.</summary>
    public void SetOutputDevice(string? deviceId)
    {
        if (deviceId == OutputDeviceId) return;
        Pause();
        _output?.Dispose();
        _output = null;
        OutputDeviceId = deviceId;
    }

    /// <summary>Move the cursor safely, restarting playback if the new position is playable.</summary>
    public void Seek(long frame)
    {
        var resume = IsPlaying;
        Pause();

        _plan?.Reset();
        Interlocked.Exchange(ref _position, Math.Max(0, frame));
        if (resume && Position < (_plan?.Duration ?? 0)) Play();
    }

    /// <summary>Pause, clear processor state, and rewind to the timeline origin.</summary>
    public void Stop()
    {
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
            Volatile.Write(ref _playing, 0);
            return;
        }

        if (!ReferenceEquals(plan, _renderedPlan))
        {
            // Only this thread may copy envelopes/delays from the previously rendered graph.
            if (_renderedPlan is { } previous) plan.AdoptStateFrom(previous);
            _renderedPlan = plan;
        }

        plan.Render(position, output);
        OutputMeter.Measure(output);

        // Advance in frames, not interleaved samples, and never beyond the project endpoint.
        var next = Math.Min(plan.Duration, position + output.Length / plan.Format.Channels);
        Interlocked.Exchange(ref _position, next);
        if (next >= plan.Duration) Volatile.Write(ref _playing, 0);
    }

    /// <summary>Stop callbacks before disposing the output device.</summary>
    public void Dispose()
    {
        Pause();
        _output?.Dispose();
        _output = null;
    }
}
