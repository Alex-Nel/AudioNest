using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>Immutable frame-addressed PCM. Readers live as long as their prepared graph.
/// Destinations contain complete interleaved frames. Acquire readers outside the audio callback.</summary>
public interface IAudioSource
{
    PcmFormat Format { get; }
    long FrameCount { get; }
    IRealtimeAudioReader Realtime { get; }
    IOfflineAudioReader Offline { get; }
}

public interface IRealtimeAudioReader
{
    bool AlwaysResident => false;

    /// <summary>Guarantee all subreads until Release, or return false holding nothing.
    /// Evicting readers must pin the range. No allocation, I/O or waiting.
    /// Reservations can overlap and release in reverse order.</summary>
    bool TryReserve(long startFrame, int frames);
    void Release(long startFrame, int frames);

    /// <summary>Copy resident audio only. Never wait, allocate or perform I/O. False means unavailable.</summary>
    bool TryRead(long startFrame, Span<float> destination);
}

public interface IOfflineAudioReader
{
    /// <summary>Fill the entire range or fail. For preparation and offline jobs only.</summary>
    void Read(long startFrame, Span<float> destination, CancellationToken cancellationToken = default);
}

/// <summary>Stable asset identity shared by clips, history, clipboard and prepared graphs.</summary>
public sealed class AudioBuffer : IDisposable
{
    private readonly Action? _release;
    private readonly AudioStorage? _storage;
    private int _references = 1;
    private int _released;

    internal AudioBuffer(IAudioSource source, IWaveform waveform, Action release) : this(source, waveform) =>
        _release = release;

    internal AudioBuffer(IAudioSource source, IWaveform waveform, Action release, AudioStorage storage)
        : this(source, waveform, release)
    {
        _storage = storage;
        Interlocked.Increment(ref storage.LiveBuffers);
    }

    public bool IsDiskBacked => Source is DiskPcm;

    /// <summary>Keep backing stores alive across library replacement, without copying PCM.</summary>
    public static IDisposable Retain(IEnumerable<AudioBuffer> buffers) => new Lease(buffers);

    private sealed class Lease : IDisposable
    {
        private AudioBuffer[]? _held;

        public Lease(IEnumerable<AudioBuffer> buffers)
        {
            var held = buffers.Where(b => b._release is not null).Distinct().ToArray();
            for (var i = 0; i < held.Length; i++)
            {
                if (held[i].TryRetain()) continue;
                while (i > 0) held[--i].Release();
                throw new ObjectDisposedException(nameof(AudioBuffer));
            }
            _held = held;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _held, null) is { } held)
                foreach (var buffer in held) buffer.Release();
        }
    }

    private bool TryRetain()
    {
        var count = Volatile.Read(ref _references);
        while (count != 0)
        {
            var previous = Interlocked.CompareExchange(ref _references, count + 1, count);
            if (previous == count)
            {
                if (_storage is not null) Interlocked.Increment(ref _storage.Leases);
                return true;
            }
            count = previous;
        }
        return false;
    }

    private void Release(bool lease = true)
    {
        if (lease && _storage is not null) Interlocked.Decrement(ref _storage.Leases);
        if (Interlocked.Decrement(ref _references) != 0) return;

        _release?.Invoke();
        if (_storage is not null) Interlocked.Decrement(ref _storage.LiveBuffers);
    }

    /// <summary>Release the initial builder ownership. Other leases are independent.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0) Release(lease: false);
    }

    public AudioBuffer(DecodedAudio audio, CancellationToken cancellationToken = default)
        : this(new MemoryAudioSource(audio), cancellationToken) { }
    private AudioBuffer(MemoryAudioSource source, CancellationToken cancellationToken)
        : this(source, new WaveformCache(source, cancellationToken)) { }

    public AudioBuffer(IAudioSource source, IWaveform waveform)
    {
        source.Format.Validate();
        if (source.FrameCount <= 0) throw new InvalidDataException("Audio contains no complete frames.");
        Source = source;
        Waveform = waveform;
    }

    public IAudioSource Source { get; }
    public IWaveform Waveform { get; }
    public PcmFormat Format => Source.Format;
    public long FrameCount => Source.FrameCount;
    public WavePeak Peak(long from, long to, bool mono = false) => Waveform.Peak(from, to, mono);

    // Single-frame inspection only. Mixing and baking use contiguous ranges.
    public float Sample(long frame, int channel)
    {
        Span<float> samples = stackalloc float[Format.Channels];
        Source.Offline.Read(frame, samples);
        return samples[channel];
    }
}

internal sealed class MemoryAudioSource : IAudioSource, IRealtimeAudioReader, IOfflineAudioReader
{
    private readonly float[] _samples;
    public PcmFormat Format { get; }
    public long FrameCount => _samples.LongLength / Format.Channels;
    public IRealtimeAudioReader Realtime => this;
    public bool AlwaysResident => true;
    public bool TryReserve(long startFrame, int frames) => startFrame >= 0 && frames >= 0 && startFrame <= FrameCount - frames;
    public void Release(long startFrame, int frames) { }
    public IOfflineAudioReader Offline => this;

    public MemoryAudioSource(DecodedAudio audio)
    {
        audio.Format.Validate();
        if (audio.Samples.Length == 0 || audio.Samples.Length % audio.Format.Channels != 0)
            throw new InvalidDataException("Audio contains no complete frames.");
        Format = audio.Format;
        _samples = audio.Samples;
    }

    internal ReadOnlySpan<float> Range(long start, int samples) =>
        _samples.AsSpan(checked((int)(start * Format.Channels)), samples);

    public bool TryRead(long startFrame, Span<float> destination)
    {
        if (startFrame < 0 || destination.Length % Format.Channels != 0 ||
            startFrame > FrameCount - destination.Length / Format.Channels) return false;
        Range(startFrame, destination.Length).CopyTo(destination);
        return true;
    }

    public void Read(long startFrame, Span<float> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryRead(startFrame, destination)) throw new ArgumentOutOfRangeException(nameof(startFrame));
    }
}
