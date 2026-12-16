using AudioNest.Hardware;
using AudioNest.Domain;

namespace AudioNest.Audio;

public interface IAudioLibrary : IWaveformProvider, IDisposable
{
    AudioStorage Storage { get; }
    AudioBuffer this[Guid assetId, PcmFormat format] { get; }
    Task<AudioBuffer> DecodeAsync(string path, PcmFormat format, CancellationToken cancellationToken = default,
        IProgress<long>? progress = null);
    Task<IReadOnlyDictionary<Guid, AudioBuffer>> StageAsync(AudioProject project, int rate,
        bool reuseVariants, CancellationToken cancellationToken = default, IProgress<double>? progress = null);
    void Add(Guid assetId, AudioBuffer buffer);
    /// <summary>Build a private index. The returned control-thread swap must not fail or perform I/O.</summary>
    IMediaPublication StagePublication(IReadOnlyDictionary<Guid, AudioBuffer> sources, bool replace);
    void Prune(IEnumerable<AudioProject> history);
    void Clear();
}

public interface IMediaPublication : IDisposable
{
    void Commit();
}

/// <summary>Control-thread-owned cache. Prepare a render plan before entering the audio callback.</summary>
public sealed class AudioLibrary(IAudioDecoder backend, AudioStorage? storage = null) : IAudioLibrary
{
    public AudioStorage Storage { get; } = storage ?? new();
    public int WaveformRevision => Storage.Tiles.Revision;
    public void DiscardPendingColumns() => Storage.Tiles.DiscardPending();
    private IDisposable? _owners;
    private Dictionary<(Guid Id, PcmFormat Format), AudioBuffer> _buffers = [];
    private bool _disposed;
    public IWaveform GetWaveform(Guid assetId, PcmFormat format) => this[assetId, format].Waveform;
    /// <summary>Retrieve a previously decoded asset in the requested playback format.</summary>
    public AudioBuffer this[Guid assetId, PcmFormat format] => _buffers.TryGetValue((assetId, format), out var buffer)
        ? buffer : throw new InvalidOperationException("Audio asset has not been loaded.");
    /// <summary>Check whether the asset has already been decoded in this format.</summary>
    public bool TryGet(Guid assetId, PcmFormat format, out AudioBuffer? buffer) => _buffers.TryGetValue((assetId, format), out buffer);

    private AudioBuffer Decode(string path, PcmFormat format, CancellationToken token, IProgress<long>? progress)
    {
        if (backend is IAudioDecoderFactory factory)
            return Storage.Cache?.Decode(factory, Storage, path, format, token, progress)
                ?? StreamingDecoder.Decode(factory, Storage, path, format, token, progress);
        // Compatibility for adapters that supply already materialized PCM.
        var decoded = backend.Decode(path, format, token);
        token.ThrowIfCancellationRequested();
        if (decoded.Format != format) throw new InvalidDataException("Decoded audio does not match the requested sample rate.");
        using var spool = Storage.Create(format, decoded.FrameCount);
        spool.Append(decoded.Samples);
        return spool.Complete(token);
    }

    public Task<AudioBuffer> DecodeAsync(string path, PcmFormat format, CancellationToken cancellationToken = default,
        IProgress<long>? progress = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Task.Run(() => Decode(path, format, cancellationToken, progress), cancellationToken);
    }

    // Open must not reuse IDs from the old project. Rate conversion may reuse an existing variant.
    public async Task<IReadOnlyDictionary<Guid, AudioBuffer>> StageAsync(AudioProject project, int rate,
        bool reuseVariants, CancellationToken cancellationToken = default, IProgress<double>? progress = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var staged = new Dictionary<Guid, AudioBuffer>();
        var format = new PcmFormat(rate, 2);
        try
        {
            foreach (var asset in project.Assets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var buffer = reuseVariants && TryGet(asset.Id, format, out var cached)
                    ? cached! : await DecodeAsync(asset.Path, format, cancellationToken);
                staged.Add(asset.Id, buffer);
                if (rate == project.SampleRate && buffer.FrameCount != asset.FrameCount)
                    throw new InvalidDataException("Project media length has changed.");
                progress?.Report((double)staged.Count / project.Assets.Length);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return staged;
        }
        catch
        {
            foreach (var buffer in staged.Values) buffer.Dispose();
            throw;
        }
    }

    /// <summary>Decode media on the control thread and cache its prepared buffer.</summary>
    public AudioBuffer Load(Guid assetId, string path, PcmFormat format, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var buffer = Decode(path, format, cancellationToken, null);
        Add(assetId, buffer);
        return buffer;
    }

    private sealed class Publication(AudioLibrary library, Dictionary<(Guid, PcmFormat), AudioBuffer> next)
        : IMediaPublication
    {
        private IDisposable? _lease = AudioBuffer.Retain(next.Values);
        public void Commit()
        {
            var previous = library._owners;
            library._buffers = next;
            library._owners = _lease;
            _lease = null;
            previous?.Dispose();
        }

        public void Dispose() => _lease?.Dispose();
    }

    public IMediaPublication StagePublication(IReadOnlyDictionary<Guid, AudioBuffer> sources, bool replace)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var next = replace ? new Dictionary<(Guid, PcmFormat), AudioBuffer>() : new(_buffers);
        foreach (var (id, buffer) in sources) next[(id, buffer.Format)] = buffer;
        return new Publication(this, next);
    }

    /// <summary>Release variants no longer reachable after history eviction or branching.</summary>
    public void Prune(IEnumerable<AudioProject> history)
    {
        var keep = new HashSet<(Guid, PcmFormat)>();
        foreach (var project in history)
        {
            var format = new PcmFormat(project.SampleRate, 2);
            foreach (var asset in project.Assets) keep.Add((asset.Id, format));
        }
        var next = _buffers.Where(entry => keep.Contains(entry.Key)).ToDictionary();
        if (next.Count == _buffers.Count) return;
        using var publication = new Publication(this, next);
        publication.Commit();
    }

    /// <summary>Drop the library's references. Clipboard, exports and callback graphs retain their sources.</summary>
    public void Clear()
    {
        _buffers.Clear();
        _owners?.Dispose();
        _owners = null;
    }
    /// <summary>Register a prepared buffer under its asset ID and actual format.</summary>
    public void Add(Guid assetId, AudioBuffer buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var publication = StagePublication(new Dictionary<Guid, AudioBuffer> { [assetId] = buffer }, false);
        publication.Commit();
        buffer.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        Clear();
    }
}
