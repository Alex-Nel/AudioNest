using AudioNest.Audio;

namespace AudioNest.Plugins;

/// <summary>Private stereo working media for one offline chain. Never mutate a project source.</summary>
public interface IPluginAudioStream : IOfflineAudioReader
{
    long FrameCount { get; }
    int SampleRate { get; }
    void Write(long startFrame, ReadOnlySpan<float> samples);
    void Transform(Action<Span<float>> process);
}

internal sealed class PluginAudioStream(float[] samples, int sampleRate, CancellationToken job = default) : IPluginAudioStream
{
    public long FrameCount => samples.LongLength / 2;
    public int SampleRate => sampleRate;

    public void Read(long startFrame, Span<float> destination, CancellationToken cancellationToken = default)
    {
        job.ThrowIfCancellationRequested();
        cancellationToken.ThrowIfCancellationRequested();
        samples.AsSpan(checked((int)startFrame * 2), destination.Length).CopyTo(destination);
    }

    public void Write(long startFrame, ReadOnlySpan<float> block)
    {
        job.ThrowIfCancellationRequested();
        block.CopyTo(samples.AsSpan(checked((int)startFrame * 2)));
    }

    public void Transform(Action<Span<float>> process)
    {
        const int blockSamples = AudioBlock.Frames * 2;
        for (long at = 0; at < samples.Length; at += blockSamples)
        {
            job.ThrowIfCancellationRequested();
            process(samples.AsSpan((int)at, Math.Min(blockSamples, samples.Length - (int)at)));
        }
    }
}

internal sealed class SpoolAudioStream(AudioSpool spool, int rate, CancellationToken job) : IPluginAudioStream
{
    // A disk transfer contains eight mixer quanta (64 KiB of stereo PCM).
    // Keep RAM jobs small, including when the shared RAM budget is nearly full.
    internal const int DiskFrames = 8 * AudioBlock.Frames;
    private const int WindowSamples = DiskFrames * 2;
    private float[]? _windows;
    private long _readStart, _writeStart;
    private int _readFrames, _writeFrames;

    internal CancellationToken Token => job;
    public long FrameCount => spool.FrameCount;
    public int SampleRate => rate;

    public void Read(long startFrame, Span<float> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_windows is null || destination.Length > WindowSamples)
        {
            spool.Read(startFrame, destination, job);
            return;
        }

        job.ThrowIfCancellationRequested();
        // RNNoise can reread a short overlap for resampling. Refill from
        // the requested frame if the complete input no longer fits.
        if (destination.Length % 2 != 0 || startFrame < 0 || startFrame > FrameCount - destination.Length / 2)
            throw new ArgumentOutOfRangeException(nameof(startFrame));
        if (startFrame < _readStart || startFrame - _readStart > _readFrames - destination.Length / 2)
        {
            _readStart = startFrame;
            _readFrames = (int)Math.Min(DiskFrames, FrameCount - startFrame);
            spool.Read(startFrame, _windows.AsSpan(0, _readFrames * 2), job);
        }
        _windows.AsSpan((int)(startFrame - _readStart) * 2, destination.Length).CopyTo(destination);
    }

    public void Write(long startFrame, ReadOnlySpan<float> samples)
    {
        job.ThrowIfCancellationRequested();
        if (_windows is null)
        {
            spool.Write(startFrame, samples);
            return;
        }

        if (samples.Length % 2 != 0 || startFrame < 0 || startFrame > FrameCount - samples.Length / 2)
            throw new ArgumentOutOfRangeException(nameof(startFrame));
        if (startFrame != _writeStart + _writeFrames || samples.Length > (DiskFrames - _writeFrames) * 2)
            Flush();
        if (samples.Length > WindowSamples)
        {
            spool.Write(startFrame, samples);
            return;
        }
        if (_writeFrames == 0) _writeStart = startFrame;
        samples.CopyTo(_windows.AsSpan(WindowSamples + _writeFrames * 2));
        _writeFrames += samples.Length / 2;
    }

    private void Flush()
    {
        if (_writeFrames == 0) return;
        job.ThrowIfCancellationRequested();
        spool.Write(_writeStart, _windows.AsSpan(WindowSamples, _writeFrames * 2));
        _writeFrames = 0;
    }

    // Only the native host and RNNoise guarantee that output never overwrites
    // future input. Their independent read/write positions account for latency.
    // Flush before the next stage or checkpoint, and discard on failure.
    internal void RunSequential(Action<IPluginAudioStream> render)
    {
        if (!spool.IsDiskBacked || FrameCount <= AudioBlock.Frames)
        {
            render(this);
            return;
        }
        using var scratch = new OfflineScratch(WindowSamples * 2);
        var buffered = new SpoolAudioStream(spool, rate, job) { _windows = scratch.Buffer };
        try
        {
            render(buffered);
            buffered.Flush();
        }
        finally { buffered._windows = null; }
    }

    // Custom renderers can interleave random access with their transforms.
    public void Transform(Action<Span<float>> process) => Visit(process, true, AudioBlock.Frames);

    internal void VisitBuiltIns(Action<Span<float>> process, bool write) =>
        Visit(process, write, spool.IsDiskBacked ? DiskFrames : AudioBlock.Frames);

    private void Visit(Action<Span<float>> process, bool write, int frames)
    {
        using var scratch = new OfflineScratch(frames * 2);
        for (long at = 0; at < FrameCount; at += frames)
        {
            var block = scratch.Samples[..((int)Math.Min(frames, FrameCount - at) * 2)];
            Read(at, block);
            for (var i = 0; i < block.Length; i += AudioBlock.Frames * 2)
            {
                job.ThrowIfCancellationRequested();
                process(block.Slice(i, Math.Min(AudioBlock.Frames * 2, block.Length - i)));
            }
            if (write) Write(at, block);
        }
    }
}
