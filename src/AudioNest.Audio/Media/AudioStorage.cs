using AudioNest.Hardware;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace AudioNest.Audio;

/// <summary>One editor's budget, shared by imports, clock variants and plugin bakes.</summary>
public sealed partial class AudioStorage
{
    private const int MiB = 1024 * 1024;
    public static string DefaultRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioNest");

    private readonly long _budget;
    private long _reserved;
    private readonly Lazy<string> _directory;

    internal long Budget => _budget;
    internal long LiveBuffers, Leases;
    internal long Bakes, Reuses, BakeFailures, BakeTicks;

    // Forked plugin indexes share this storage, including for detached exports.
    public void RecordBake(long started, bool succeeded)
    {
        if (!succeeded)
        {
            Interlocked.Increment(ref BakeFailures);
            return;
        }

        Interlocked.Add(ref BakeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started);
        Interlocked.Increment(ref Bakes);
    }

    public void RecordBakeReuse() => Interlocked.Increment(ref Reuses);

    public int AssetLimit { get; }
    public AudioCache? Cache { get; }
    internal WaveformTiles Tiles { get; } = new();
    internal PlaybackIo Io { get; } = new();
    public long ResidentBytes => Interlocked.Read(ref _reserved);

    public AudioStorage(string? cacheDirectory = null, int assetLimit = 16 * MiB, long memoryBudget = 96 * MiB,
        AudioCache? cache = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(assetLimit);
        ArgumentOutOfRangeException.ThrowIfNegative(memoryBudget);
        AssetLimit = assetLimit;
        Cache = cache;
        _budget = memoryBudget;
        _directory = new(() => Initialize(cacheDirectory ?? Path.Combine(DefaultRoot, "Cache")),
            LazyThreadSafetyMode.PublicationOnly);
    }

    private static string Initialize(string path)
    {
        Directory.CreateDirectory(path);

        // Each file is its own ownership lock. Never recurse or touch user media.
        foreach (var file in Directory.EnumerateFiles(path, "an-*.pcm"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length != 35 || !Guid.TryParseExact(name.AsSpan(3), "N", out _)) continue;
            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                using var abandoned = File.OpenHandle(file, FileMode.Open, FileAccess.Read,
                    FileShare.Delete);
                if (DiskPcm.HasSignature(abandoned)) File.Delete(file);
            }
            catch (IOException) { } // Still in use by this or another editor.
            catch (UnauthorizedAccessException) { }
        }
        return path;
    }

    internal void CheckSpace(long expectedBytes)
    {
        var directory = _directory.Value;
        try { AudioDiskSpace.Require(directory, expectedBytes, "the audio cache"); }
        catch (IOException) when (Cache is not null)
        {
            Cache.Reclaim();
            AudioDiskSpace.Require(directory, expectedBytes, "the audio cache");
        }
    }

    internal SafeFileHandle CreateFile(long expectedBytes, AudioCache.Candidate? candidate)
    {
        CheckSpace(expectedBytes);
        return CreateFile(candidate);
    }

    private SafeFileHandle CreateFile(AudioCache.Candidate? candidate)
    {
        SafeFileHandle? file = null;
        try { file = candidate?.Create(); }
        catch (Exception e) when (AudioCache.Unavailable(e)) { }
        file ??= File.OpenHandle(Path.Combine(_directory.Value, $"an-{Guid.NewGuid():N}.pcm"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
        try
        {
            RandomAccess.Write(file, DiskPcm.Signature, 0);
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal bool Reserve(long bytes)
    {
        if (Interlocked.Add(ref _reserved, bytes) <= _budget) return true;
        Return(bytes);
        return false;
    }

    internal void Return(long bytes) => Interlocked.Add(ref _reserved, -bytes);

    public AudioSpool Create(PcmFormat format, long expectedFrames = 0) => new(this, format, expectedFrames);

    // Effect chains have a fixed duration. Their working array can become the
    // immutable result, unlike an import whose final length is unknown.
    internal AudioSpool CreateBake(PcmFormat format, long frames) => new(this, format, frames, bake: true);
}

/// <summary>Private append/overwrite store. Only Complete can publish its contents.</summary>
public sealed class AudioSpool : IDisposable, IOfflineAudioReader
{
    private readonly AudioStorage _storage;
    private readonly AudioCache.Candidate? _candidate;
    private readonly PcmFormat _format;
    private const int ChunkSamples = 16384;
    private readonly List<float[]> _chunks = [];
    private float[]? _bake;
    private SafeFileHandle? _file;
    private long _samples;
    private long _nextSpaceCheck = 8 * 1024 * 1024;
    private long _reserved;
    private bool _closed;

    internal PcmFormat Format => _format;
    internal bool IsDiskBacked => _file is not null;
    public long FrameCount => _samples / _format.Channels;

    internal AudioSpool(AudioStorage storage, PcmFormat format, long expectedFrames,
        AudioCache.Candidate? candidate = null, bool bake = false)
    {
        format.Validate();
        ArgumentOutOfRangeException.ThrowIfNegative(expectedFrames);
        _storage = storage;
        _candidate = candidate;
        _format = format;

        var bytes = checked(expectedFrames * format.Channels * sizeof(float));
        if (bake && bytes > 0 && bytes <= storage.AssetLimit)
        {
            // Preserve the minimum working reservation used by checkpoint
            // admission, then charge only the exact PCM size on publication.
            var working = Math.Max(bytes, ChunkSamples * sizeof(float));
            if (storage.Reserve(working))
            {
                try { _bake = GC.AllocateUninitializedArray<float>((int)(bytes / sizeof(float))); }
                catch { storage.Return(working); throw; }
                _reserved = working;
                return;
            }
        }
        if (bake || bytes > storage.AssetLimit) _file = storage.CreateFile(EstimatedBytes(bytes), _candidate);
    }

    // Includes the header and waveform pyramid even for mono PCM.
    private static long EstimatedBytes(long bytes) => checked(bytes + bytes / 32 + 4096);

    internal void Preflight(long frames)
    {
        var bytes = checked(frames * _format.Channels * sizeof(float));
        if (bytes > _storage.AssetLimit) _storage.CheckSpace(EstimatedBytes(bytes));
    }

    private void Spill()
    {
        _file = _storage.CreateFile(EstimatedBytes(_samples * sizeof(float)), _candidate);
        long at = 0;
        foreach (var chunk in _chunks)
        {
            var count = (int)Math.Min(chunk.Length, _samples - at);
            WriteFile(at, chunk.AsSpan(0, count));
            at += count;
        }
        DropChunks();
    }

    private void DropChunks()
    {
        _chunks.Clear();
        _storage.Return(_reserved);
        _reserved = 0;
    }

    private void WriteFile(long at, ReadOnlySpan<float> data)
    {
        _storage.Io.Yield();
        RandomAccess.Write(_file!, MemoryMarshal.AsBytes(data), checked(DiskPcm.HeaderBytes + at * sizeof(float)));
    }

    public void Append(ReadOnlySpan<float> data)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (data.Length % _format.Channels != 0) throw new InvalidDataException("Incomplete PCM frame.");
        if (_bake is not null)
        {
            if (!data.TryCopyTo(_bake.AsSpan((int)_samples))) throw new InvalidDataException("Effect render exceeded its duration.");
            _samples += data.Length;
            return;
        }
        if (_file is null && _samples + data.Length > _storage.AssetLimit / sizeof(float)) Spill();
        while (!data.IsEmpty)
        {
            if (_file is not null)
            {
                if (_samples >= _nextSpaceCheck)
                {
                    _storage.CheckSpace(_samples / 8 + data.Length * sizeof(float));
                    _nextSpaceCheck = _samples + 8 * 1024 * 1024;
                }
                WriteFile(_samples, data);
                _samples += data.Length;
                return;
            }
            var offset = (int)(_samples % ChunkSamples);
            if (offset == 0)
            {
                const int bytes = ChunkSamples * sizeof(float);
                if (!_storage.Reserve(bytes)) { Spill(); continue; }
                _reserved += bytes;
                _chunks.Add(new float[ChunkSamples]);
            }
            var count = Math.Min(data.Length, ChunkSamples - offset);
            data[..count].CopyTo(_chunks[^1].AsSpan(offset));
            _samples += count;
            data = data[count..];
        }
    }

    private long Offset(long frame, int samples)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (frame < 0 || samples % _format.Channels != 0 || frame > FrameCount - samples / _format.Channels)
            throw new ArgumentOutOfRangeException(nameof(frame));
        return frame * _format.Channels;
    }

    public void Read(long startFrame, Span<float> destination, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var at = Offset(startFrame, destination.Length);
        if (_bake is not null)
        {
            _bake.AsSpan((int)at, destination.Length).CopyTo(destination);
            return;
        }
        if (_file is not null)
        {
            _storage.Io.Yield(cancellationToken);
            DiskPcm.ReadExactly(_file, checked(DiskPcm.HeaderBytes + at * sizeof(float)), MemoryMarshal.AsBytes(destination));
            return;
        }
        while (!destination.IsEmpty)
        {
            var offset = (int)(at % ChunkSamples);
            var count = Math.Min(destination.Length, ChunkSamples - offset);
            _chunks[(int)(at / ChunkSamples)].AsSpan(offset, count).CopyTo(destination);
            destination = destination[count..];
            at += count;
        }
    }

    public void Write(long startFrame, ReadOnlySpan<float> data)
    {
        var at = Offset(startFrame, data.Length);
        if (_bake is not null) { data.CopyTo(_bake.AsSpan((int)at)); return; }
        if (_file is not null) { WriteFile(at, data); return; }
        while (!data.IsEmpty)
        {
            var offset = (int)(at % ChunkSamples);
            var count = Math.Min(data.Length, ChunkSamples - offset);
            data[..count].CopyTo(_chunks[(int)(at / ChunkSamples)].AsSpan(offset));
            data = data[count..];
            at += count;
        }
    }

    public AudioBuffer Complete(CancellationToken token = default) => Complete(token, true);

    // Bakes are never displayed or persisted as reusable source assets. Keep
    // the finite-sample check normally performed by waveform construction.
    internal AudioBuffer CompleteBake(CancellationToken token) => Complete(token, false);

    private AudioBuffer Complete(CancellationToken token, bool buildWaveform)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        token.ThrowIfCancellationRequested();
        if (_samples == 0) throw new InvalidDataException("The file contains no decodable audio.");
        var bytes = checked(_samples * sizeof(float));
        if (_bake is not null)
        {
            if (buildWaveform || _samples != _bake.Length) throw new InvalidDataException("Incomplete effect render.");
            ValidateSamples(_bake, token);
            var storage = _storage;
            var source = new MemoryAudioSource(new(_format, _bake));
            var buffer = new AudioBuffer(source, AudioStorage.NoWaveform.Instance, () => storage.Return(bytes), storage);
            // Transfer the reservation with the samples. Even a retained plugin
            // stream cannot write into the published buffer after this point.
            _reserved -= bytes;
            Dispose();
            return buffer;
        }
        if (_file is null && _storage.Reserve(bytes))
        {
            try
            {
                var samples = new float[checked((int)_samples)];
                Read(0, samples, token);
                var source = new MemoryAudioSource(new(_format, samples));
                var storage = _storage;
                if (!buildWaveform) ValidateSamples(samples, token);
                IWaveform peaks = buildWaveform ? new WaveformCache(source, token) : AudioStorage.NoWaveform.Instance;
                var buffer = new AudioBuffer(source, peaks, () => storage.Return(bytes), storage);
                Dispose();
                return buffer;
            }
            catch { _storage.Return(bytes); throw; }
        }
        if (_file is null) Spill();
        if (buildWaveform) _storage.CheckSpace(bytes / 32);
        var disk = new DiskPcm(_file!, _format, FrameCount, _storage.Io);
        IWaveform waveform = AudioStorage.NoWaveform.Instance;
        if (buildWaveform) waveform = new DiskWaveform(disk, _storage.Tiles, token);
        else
        {
            using var rental = new OfflineScratch(16384);
            var scratch = rental.Samples;
            for (long at = 0; at < FrameCount;)
            {
                var frames = (int)Math.Min(FrameCount - at, scratch.Length / _format.Channels);
                var block = scratch[..(frames * _format.Channels)];
                disk.Read(at, block, token);
                ValidateSamples(block, token);
                at += frames;
            }
        }
        var result = new AudioBuffer(disk, waveform, disk.Close, _storage);
        _file = null;
        _closed = true;
        return result;
    }

    private static void ValidateSamples(ReadOnlySpan<float> samples, CancellationToken token)
    {
        for (var i = 0; i < samples.Length; i += ChunkSamples)
        {
            token.ThrowIfCancellationRequested();
            if (!AudioBlock.WithinCeiling(samples.Slice(i, Math.Min(ChunkSamples, samples.Length - i)), float.MaxValue))
                throw new InvalidDataException("Audio contains non-finite samples.");
        }
    }

    public void Dispose()
    {
        _closed = true;
        _bake = null;
        DropChunks();
        _file?.Dispose();
        _file = null;
    }
}
