using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>Playback position and running state exposed to the UI without a timer-owned clock.</summary>
public interface ITransportClock
{
    long Position { get; }
    bool IsPlaying { get; }
}

public readonly record struct TransportState(long Position, long Duration, int SampleRate, bool IsPlaying,
    bool WaitingForAudio, Exception? ReadError = null, long Underruns = 0);

public interface IAudioTransport : ITransportClock
{
    TransportState State { get; }
    bool StopAtProjectEnd { get; set; }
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
    internal int OutputChannels => _stereoScratch is null ? 2 : 1;
    internal PlaybackMetrics Metrics { get; } = new();
    internal ReadAhead? Reader => _prefetch;
    private RenderPlan? _plan;
    private RenderPlan? _renderedPlan;
    private long _position;
    private int _playing;
    private volatile bool _stopAtProjectEnd = true;
    public bool StopAtProjectEnd
    {
        get => _stopAtProjectEnd;
        set => _stopAtProjectEnd = value;
    }
    private bool _waitingForAudio;
    private ReadAhead? _prefetch;
    private readonly object _startup = new();
    private Exception? _startError;
    private long _underruns;
    public string? OutputDeviceId { get; private set; }
    public long Position => Interlocked.Read(ref _position);
    public bool IsPlaying => Volatile.Read(ref _playing) != 0;
    public AudioPeakMeter OutputMeter { get; } = new();
    public float ReadOutputPeak() => OutputMeter.ReadAndReset();
    public TransportState State => new(Position, _plan?.Duration ?? 0, _plan?.Format.SampleRate ?? 0, IsPlaying,
        Volatile.Read(ref _waitingForAudio), Volatile.Read(ref _startError) ?? _prefetch?.Error, Interlocked.Read(ref _underruns));

    internal Task ReaderCompletion { get; private set; } = Task.CompletedTask;

    // The installed plan is the control thread's reuse snapshot. The callback
    // may still be rendering an older, protected window during a live edit.
    internal RenderPlan? CurrentPlan => Volatile.Read(ref _plan);

    private ReadAhead CreateReader()
    {
        var reader = new ReadAhead(() => CurrentPlan, () => Position, ReaderCompletion, Metrics);
        ReaderCompletion = reader.Completion;
        return reader;
    }

    private void FinishPlayback()
    {
        Volatile.Read(ref _prefetch)?.Finish();
        Volatile.Write(ref _playing, 0);
    }

    private void Replace(RenderPlan plan)
    {
        // The callback can skip over a published reprocess when edits arrive
        // quickly. Carry its reset through every later plan, even a preview.
        plan.LiveStateGeneration = (_plan?.LiveStateGeneration ?? 0) + (plan.ResetOnHandoff ? 1 : 0);
        var old = Interlocked.Exchange(ref _plan, plan);
        // A callback only holds managed processors and protected page arrays.
        // The I/O worker separately leases the underlying files during each fill.
        if (old != plan) old?.Dispose();
    }

    /// <summary>Replace the playback graph, stopping and disposing the old output device first.</summary>
    public void SetPlan(RenderPlan plan, long? position = null)
    {
        Lifetime.EnsureIdle();
        Pause();
        ReleaseOutput();
        // The edit cursor may be in silent timeline space. Rebuilding after a
        // cut/trim/delete must not silently relocate the next paste or recording.
        if (position.HasValue) Interlocked.Exchange(ref _position, Math.Max(0, position.Value));
        Replace(plan);
    }

    /// <summary>Publish a freshly prepared same-format graph at the next callback.
    /// Never mutate or render the published graph from the control thread.</summary>
    public void UpdatePlan(RenderPlan plan)
    {
        Lifetime.EnsureIdle();
        // The open device cannot change format during live playback.
        if (_plan is { } current && plan.Format != current.Format)
            throw new ArgumentException("Live plan updates must preserve the output format.", nameof(plan));

        if (IsPlaying && plan.DiskVoices.Length != 0) _prefetch ??= CreateReader();
        Replace(plan);
        if (!IsPlaying) _prefetch?.Finish();
    }

    /// <summary>Start playback, rewinding only when the cursor is already at the end.</summary>
    public void Play()
    {
        Lifetime.EnsurePlayable();
        if (_plan is null || _plan.Duration == 0 || IsPlaying) return;

        if (_prefetch is not null) Quiesce();
        if (StopAtProjectEnd && Position >= _plan.Duration)
        {
            _output?.Stop();
            _plan.Reset();
            Interlocked.Exchange(ref _position, 0);
        }

        _output ??= backend.OpenOutput(_plan.Format with { Channels = OutputChannels }, Render, OutputDeviceId);
        if (_plan.DiskVoices.Length != 0)
        {
            Volatile.Write(ref _waitingForAudio, true);
            _prefetch = CreateReader();
        }
        Volatile.Write(ref _playing, 1);
        if (_prefetch is { } reader)
        {
            _ = StartPrimed(reader);
            return;
        }

        // If starting the output fails, do not report an active transport.
        try { _output.Start(); }
        catch { Quiesce(); throw; }
    }

    private async Task StartPrimed(ReadAhead reader)
    {
        var primed = reader.Primed;
        await primed.ConfigureAwait(false);
        // A seek or pause can supersede this start while the disk is busy.
        // This gate is never taken by Render.
        lock (_startup)
        {
            if (!ReferenceEquals(reader, _prefetch) || primed != reader.Primed || !IsPlaying) return;
            Volatile.Write(ref _waitingForAudio, false);
            if (reader.Error is null)
            {
                try { _output!.Start(); return; }
                catch (Exception error) { Volatile.Write(ref _startError, error); }
            }
            FinishPlayback();
        }
    }

    /// <summary>Quiesce device callbacks and clear the output meter without moving the cursor.</summary>
    public void Pause()
    {
        Lifetime.EnsureOpen();
        Quiesce();
    }

    private void Quiesce()
    {
        ReadAhead? previous;
        lock (_startup)
        {
            Volatile.Write(ref _playing, 0);
            previous = _prefetch;
            _prefetch = null;
            _startError = null;
        }
        try { _output?.Stop(); }
        finally { previous?.Dispose(); }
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
        frame = Math.Max(0, frame);
        if (resume && _prefetch is { } reader && _plan is { DiskVoices.Length: > 0 } plan && frame < plan.Duration)
        {
            lock (_startup) Volatile.Write(ref _playing, 0);
            _output!.Stop();
            _renderedPlan = null;
            OutputMeter.Clear();
            plan.Reset();
            Interlocked.Exchange(ref _position, frame);
            Volatile.Write(ref _waitingForAudio, true);
            if (reader.Stopped) _prefetch = reader = CreateReader();
            else reader.Reprime();
            Volatile.Write(ref _playing, 1);
            _ = StartPrimed(reader);
            return;
        }
        Pause();

        _plan?.Reset();
        Interlocked.Exchange(ref _position, frame);
        if (resume && (!StopAtProjectEnd || Position < (_plan?.Duration ?? 0))) Play();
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
            if (!ReferenceEquals(plan, Volatile.Read(ref _plan))) return;
            if (StopAtProjectEnd) FinishPlayback();
            else AdvanceThroughSilence(position, output.Length / OutputChannels);
            return;
        }

        // One callback writer. No event dispatch, logging, locks or per-block objects.
        var timed = Metrics.TimeCallbacks;
        var start = timed ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (plan.DiskVoices.Length == 0) RenderReady(plan, position, output, output.Length / OutputChannels);
        else RenderWindow(plan, position, output);

        if (timed) Metrics.Rendered(start, output.Length / OutputChannels, plan.Format.SampleRate);
    }

    // Enter/Exit protects the page arrays from worker reuse for the whole
    // callback. Do not wait for a newer window or advance the clock on a miss.
    private void RenderWindow(RenderPlan plan, long position, Span<float> output)
    {
        var reader = Volatile.Read(ref _prefetch);
        if (reader is null)
        {
            output.Clear();
            return;
        }

        if (reader.Error is not null)
        {
            FinishPlayback();
            Volatile.Write(ref _waitingForAudio, false);
            output.Clear();
            return;
        }

        var primed = reader.Enter(position, output.Length / OutputChannels);
        if (primed is null)
        {
            Miss(output);
            return;
        }

        try
        {
            // Never carry the old graph past a shortened edit boundary.
            var limit = Math.Min(primed.Duration, plan.Duration) - position;
            var samples = (int)Math.Min(output.Length / OutputChannels, limit) * OutputChannels;
            RenderReady(primed, position, output[..samples], output.Length / OutputChannels);
            output[samples..].Clear();
        }
        finally { reader.Exit(); }
    }

    private void Miss(Span<float> output)
    {
        Volatile.Read(ref _prefetch)?.Miss();
        Interlocked.Increment(ref _underruns);
        Volatile.Write(ref _waitingForAudio, true);
        output.Clear();
    }

    private void RenderReady(RenderPlan plan, long position, Span<float> output, int deviceFrames)
    {
        var frames = (int)Math.Min(plan.Duration - position, output.Length / OutputChannels);
        if (!plan.TryReserve(position, frames))
        {
            Miss(output);
            return;
        }
        bool ready;
        try
        {
            if (!ReferenceEquals(plan, _renderedPlan))
            {
                // Edits can outpace callbacks or disk read-ahead. Transfer only
                // from the graph that actually produced the preceding block.
                if (_renderedPlan is { } previous) plan.TakeLiveStateFrom(previous);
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
            Miss(output);
            return;
        }
        OutputMeter.Measure(output);

        // Count the silent remainder of a partial device block only at the
        // actual endpoint, never while waiting for a longer replacement plan.
        var next = position + frames;
        var atEnd = next >= (Volatile.Read(ref _plan)?.Duration ?? plan.Duration);
        if (atEnd && !StopAtProjectEnd)
        {
            AdvanceThroughSilence(position, deviceFrames);
            return;
        }
        Interlocked.Exchange(ref _position, next);
        if (atEnd) FinishPlayback();
    }

    private void AdvanceThroughSilence(long position, int deviceFrames)
    {
        var next = position + Math.Min(long.MaxValue - position, deviceFrames);
        Interlocked.Exchange(ref _position, next);
        if (next == long.MaxValue) FinishPlayback();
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
            _prefetch?.Dispose();
            _prefetch = null;
            _plan?.Dispose();
            _plan = null;
            _renderedPlan = null;
            ReleaseOutput();
        }
    }
}
