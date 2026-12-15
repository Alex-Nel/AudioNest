using AudioNest.Hardware;
using AudioNest.Domain;

namespace AudioNest.Audio;

public interface IAudioLibrary : IWaveformProvider, IDisposable
{
    AudioBuffer this[Guid assetId, PcmFormat format] { get; }
    Task<AudioBuffer> DecodeAsync(string path, PcmFormat format, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<Guid, AudioBuffer>> StageAsync(AudioProject project, int rate,
        bool reuseVariants, CancellationToken cancellationToken = default, IProgress<double>? progress = null);
    void Add(Guid assetId, AudioBuffer buffer);
    /// <summary>Build a private index. The returned control-thread swap must not fail or perform I/O.</summary>
    Action StagePublication(IReadOnlyDictionary<Guid, AudioBuffer> sources, bool replace);
    void Clear();
}

/// <summary>Control-thread-owned cache. Prepare a render plan before entering the audio callback.</summary>
public sealed class AudioLibrary(IAudioDecoder backend) : IAudioLibrary
{
    private Dictionary<(Guid Id, PcmFormat Format), AudioBuffer> _buffers = [];
    private bool _disposed;
    public IWaveform GetWaveform(Guid assetId, PcmFormat format) => this[assetId, format].Waveform;
    /// <summary>Retrieve a previously decoded asset in the requested playback format.</summary>
    public AudioBuffer this[Guid assetId, PcmFormat format] => _buffers.TryGetValue((assetId, format), out var buffer)
        ? buffer : throw new InvalidOperationException("Audio asset has not been loaded.");
    /// <summary>Check whether the asset has already been decoded in this format.</summary>
    public bool TryGet(Guid assetId, PcmFormat format, out AudioBuffer? buffer) => _buffers.TryGetValue((assetId, format), out buffer);

    public Task<AudioBuffer> DecodeAsync(string path, PcmFormat format, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() =>
        {
            var decoded = backend.Decode(path, format, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (decoded.Format != format) throw new InvalidDataException("Decoded audio does not match the requested sample rate.");
            return new AudioBuffer(decoded, cancellationToken);
        }, cancellationToken);
    }

    // Open must not reuse IDs from the old project. Rate conversion may reuse an existing variant.
    public async Task<IReadOnlyDictionary<Guid, AudioBuffer>> StageAsync(AudioProject project, int rate,
        bool reuseVariants, CancellationToken cancellationToken = default, IProgress<double>? progress = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var staged = new Dictionary<Guid, AudioBuffer>();
        var format = new PcmFormat(rate, 2);
        foreach (var asset in project.Assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var buffer = reuseVariants && TryGet(asset.Id, format, out var cached)
                ? cached! : await DecodeAsync(asset.Path, format, cancellationToken);
            if (rate == project.SampleRate && buffer.FrameCount != asset.FrameCount)
                throw new InvalidDataException("Project media length has changed.");
            staged.Add(asset.Id, buffer);
            progress?.Report((double)staged.Count / project.Assets.Length);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return staged;
    }

    /// <summary>Decode media on the control thread and cache its prepared buffer.</summary>
    public AudioBuffer Load(Guid assetId, string path, PcmFormat format, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var buffer = new AudioBuffer(backend.Decode(path, format, cancellationToken), cancellationToken);
        Add(assetId, buffer);
        return buffer;
    }

    public Action StagePublication(IReadOnlyDictionary<Guid, AudioBuffer> sources, bool replace)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var next = replace ? new Dictionary<(Guid, PcmFormat), AudioBuffer>() : new(_buffers);
        foreach (var (id, buffer) in sources) next[(id, buffer.Format)] = buffer;
        return () => _buffers = next;
    }

    /// <summary>Drop the library's references. Clipboard, exports and callback graphs retain their sources.</summary>
    public void Clear() => _buffers.Clear();
    /// <summary>Register a prepared buffer under its asset ID and actual format.</summary>
    public void Add(Guid assetId, AudioBuffer buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _buffers[(assetId, buffer.Format)] = buffer;
    }

    public void Dispose()
    {
        _disposed = true;
        Clear();
    }
}
