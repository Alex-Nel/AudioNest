using System.Buffers;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using AudioNest.Hardware;
using Microsoft.Win32.SafeHandles;

namespace AudioNest.Audio;

public readonly record struct AudioCacheUsage(long Bytes, int Entries, long LimitBytes);

/// <summary>Disposable, content-addressed PCM and waveform files. Originals are always required.</summary>
public sealed class AudioCache
{
    public const long DefaultLimit = 8L << 30;
    private const int DigestBytes = 16;
    private const int RetentionDays = 30;

    private readonly object _gate = new();
    private readonly string _settings;
    private long _limit;
    private int _generation;
    private bool _initialized;
    private long _hits, _misses, _evictions;

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long Evictions => Interlocked.Read(ref _evictions);

    // Diagnostics must never prune or acquire the publication gate. The scan
    // runs on a worker and may race file removal, so usage is approximate.
    public AudioCacheUsage Inspect() => Trim(long.MaxValue, inspectOnly: true);

    public string DirectoryPath { get; }
    public long LimitBytes => Interlocked.Read(ref _limit);

    public AudioCache(string directory, string settingsPath)
    {
        DirectoryPath = Path.GetFullPath(directory);
        _settings = Path.GetFullPath(settingsPath);
        _limit = DefaultLimit;
        try
        {
            if (File.Exists(_settings) && new FileInfo(_settings).Length <= 32 &&
                long.TryParse(File.ReadAllText(_settings), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
                _limit = bytes;
        }
        catch (Exception e) when (Unavailable(e)) { }
    }

    public AudioCacheUsage Usage()
    {
        lock (_gate) return Trim(LimitBytes);
    }

    public AudioCacheUsage Clear()
    {
        lock (_gate)
        {
            _generation++;
            return Trim(0);
        }
    }

    public AudioCacheUsage SetLimit(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settings)!);
            var temp = $"{_settings}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temp, bytes.ToString(CultureInfo.InvariantCulture));
                File.Move(temp, _settings, true);
            }
            finally { Delete(temp); }
            Interlocked.Exchange(ref _limit, bytes);
            _generation++;
            return Trim(bytes);
        }
    }

    internal static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException;

    internal static bool Delete(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception e) when (Unavailable(e)) { return false; }
    }

    // An open reader shares deletion. Removing the directory entry prevents
    // future hits; active plans and clipboard leases keep their own handles.
    private AudioCacheUsage Trim(long target, bool inspectOnly = false)
    {
        if (!Directory.Exists(DirectoryPath)) return new(0, 0, LimitBytes);
        if ((File.GetAttributes(DirectoryPath) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The decoded audio cache directory cannot be a link.");
        var files = new List<FileInfo>();
        long total = 0;
        var expiry = DateTime.UtcNow.AddDays(-RetentionDays);
        var expired = false;
        foreach (var file in new DirectoryInfo(DirectoryPath).EnumerateFiles("an-*"))
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var name = Path.GetFileNameWithoutExtension(file.Name);
            if (file.Extension == ".part" && name.Length == 35 && Guid.TryParseExact(name.AsSpan(3), "N", out _))
            {
                // Only abandoned staging files can be opened exclusively.
                if (inspectOnly) continue;
                try
                {
                    using (var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.None))
                        if (!DiskPcm.HasSignature(handle)) continue;
                    Delete(file.FullName);
                }
                catch (Exception e) when (Unavailable(e)) { }
                continue;
            }
            if (file.Extension != ".anpcm" || name.Length != 3 + DigestBytes * 2 ||
                name.AsSpan(3).ContainsAnyExcept("0123456789ABCDEF")) continue;
            files.Add(file);
            total += file.Length;
            expired |= file.LastWriteTimeUtc < expiry;
        }
        var count = files.Count;
        if (!inspectOnly && (total > target || expired))
        {
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total <= target && file.LastWriteTimeUtc >= expiry) break;
                try
                {
                    using var handle = Open(file.FullName);
                    if (!DiskPcm.HasSignature(handle) || !Delete(file.FullName)) continue;
                    total -= file.Length;
                    Interlocked.Increment(ref _evictions);
                    count--;
                }
                catch (Exception e) when (Unavailable(e)) { }
            }
        }
        return new(total, count, LimitBytes);
    }

    private static SafeFileHandle Open(string path) => File.OpenHandle(path, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);

    internal void Reclaim()
    {
        try { lock (_gate) Trim(0); }
        catch (Exception e) when (Unavailable(e)) { }
    }

    internal AudioBuffer Decode(IAudioDecoderFactory factory, AudioStorage storage, string path, PcmFormat format,
        CancellationToken token, IProgress<long>? progress)
    {
        token.ThrowIfCancellationRequested();
        format.Validate();
        int generation;
        try
        {
            lock (_gate)
            {
                if (!_initialized)
                {
                    Trim(LimitBytes);
                    _initialized = true;
                }
                generation = _generation;
            }
        }
        catch (Exception e) when (Unavailable(e)) { return DecodeOriginal(); }
        if (LimitBytes == 0) return DecodeOriginal();

        using var source = File.OpenRead(path);
        var stamp = File.GetLastWriteTimeUtc(path);
        var length = source.Length;

        // Bump the recipe version when conversion, codec or waveform semantics change.
        var recipe = FormattableString.Invariant($"v2:{factory.GetType().FullName}:{Path.GetExtension(path).ToLowerInvariant()}:{format.SampleRate}:{format.Channels}");
        var key = Hash(source.SafeFileHandle, length, Encoding.UTF8.GetBytes(recipe), storage.Io, token);
        var destination = Path.Combine(DirectoryPath, $"an-{Convert.ToHexString(key)}.anpcm");

        using var candidate = new Candidate(this, destination, key, generation);
        var result = TryOpen(destination, key, format, storage, token);
        if (result is null)
        {
            Interlocked.Increment(ref _misses);
            result = StreamingDecoder.Decode(factory, storage, path, format, token, progress, candidate);
        }
        else Interlocked.Increment(ref _hits);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != length || info.LastWriteTimeUtc != stamp)
                throw new IOException("The source changed while loading. Please retry.");
            if (result.Source is DiskPcm disk) candidate.Publish(disk, token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch { result.Dispose(); throw; }

        AudioBuffer DecodeOriginal() => StreamingDecoder.Decode(factory, storage, path, format, token, progress);
    }

    private static byte[] Hash(SafeFileHandle file, long length, byte[] prefix, PlaybackIo io, CancellationToken token)
    {
        var hash = new XxHash128();
        hash.Append(prefix);
        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            for (long at = 0; at < length;)
            {
                token.ThrowIfCancellationRequested();
                io.Yield(token);
                var block = buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - at));
                DiskPcm.ReadExactly(file, at, block);
                hash.Append(block);
                at += block.Length;
            }
            return hash.GetHashAndReset();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static AudioBuffer? TryOpen(string path, byte[] key, PcmFormat format, AudioStorage storage, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        SafeFileHandle? file = null;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            file = Open(path);
            if (!DiskPcm.HasSignature(file)) return null;

            var end = RandomAccess.GetLength(file) - DigestBytes;
            var disk = DiskPcm.Reopen(file, format, storage.Io, end);
            Span<byte> digest = stackalloc byte[DigestBytes];
            DiskPcm.ReadExactly(file, end, digest);
            if (!digest.SequenceEqual(Hash(file, end, key, storage.Io, token)))
                throw new InvalidDataException("Invalid cache checksum.");

            var waveform = DiskWaveform.Open(disk, storage.Tiles, end, token);
            token.ThrowIfCancellationRequested();

            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
            catch (Exception e) when (Unavailable(e)) { }

            // Hand the verified handle to the buffer only after every fallible read.
            var buffer = new AudioBuffer(disk, waveform, disk.Close, storage);
            file = null;
            return buffer;
        }
        catch (Exception e) when (e is InvalidDataException or OverflowException or EndOfStreamException)
        {
            Delete(path);
            return null;
        }
        catch (Exception e) when (Unavailable(e)) { return null; }
        finally { file?.Dispose(); }
    }

    // Only the final decoded spool is eligible. Its open handle survives
    // atomic rename or unlink, avoiding a second copy of multi-hour PCM.
    internal sealed class Candidate(AudioCache cache, string destination, byte[] key, int generation) : IDisposable
    {
        private string? _temp;

        public SafeFileHandle Create()
        {
            Directory.CreateDirectory(cache.DirectoryPath);
            var path = Path.Combine(cache.DirectoryPath, $"an-{Guid.NewGuid():N}.part");
            var file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.Read | FileShare.Delete, FileOptions.RandomAccess);
            _temp = path;
            return file;
        }

        public void Publish(DiskPcm disk, CancellationToken token)
        {
            if (_temp is null) return;
            try
            {
                var end = RandomAccess.GetLength(disk.File);
                var bytes = checked(end + DigestBytes);
                if (bytes > cache.LimitBytes) return;
                var digest = Hash(disk.File, end, key, disk.Io, token);
                RandomAccess.Write(disk.File, digest, end);
                RandomAccess.FlushToDisk(disk.File);
                lock (cache._gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (generation != cache._generation || File.Exists(destination)) return;
                    // A second editor must not race the size check. On contention
                    // its import can simply keep using its own temporary file.
                    using var publishing = File.OpenHandle(cache.DirectoryPath + ".lock",
                        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    var target = cache.LimitBytes - bytes;
                    if (cache.Trim(target).Bytes > target) return;
                    File.Move(_temp, destination);
                    _temp = null;
                }
            }
            catch (Exception e) when (Unavailable(e)) { } // The session still owns valid private PCM.
        }

        public void Dispose()
        {
            if (_temp is not null) Delete(_temp);
        }
    }
}
