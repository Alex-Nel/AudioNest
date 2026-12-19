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
    internal CancellationToken Token => job;
    public long FrameCount => spool.FrameCount;
    public int SampleRate => rate;

    public void Read(long startFrame, Span<float> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        spool.Read(startFrame, destination, job);
    }

    public void Write(long startFrame, ReadOnlySpan<float> samples)
    {
        job.ThrowIfCancellationRequested();
        spool.Write(startFrame, samples);
    }

    public void Scan(Action<Span<float>> process) => Visit(process, write: false);
    public void Transform(Action<Span<float>> process) => Visit(process, write: true);

    private void Visit(Action<Span<float>> process, bool write)
    {
        using var scratch = new OfflineScratch(AudioBlock.Frames * 2);
        for (long at = 0; at < FrameCount; at += AudioBlock.Frames)
        {
            var block = scratch.Samples[..((int)Math.Min(AudioBlock.Frames, FrameCount - at) * 2)];
            Read(at, block);
            process(block);
            if (write) Write(at, block);
        }
    }
}
