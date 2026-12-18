using System.Buffers;

namespace AudioNest.Audio;

// Temporary offline PCM only. Keep these arrays out of published media and
// callback state. The private pool retains at most eight arrays per size.
internal readonly ref struct OfflineScratch(int length)
{
    private static readonly ArrayPool<float> Pool = ArrayPool<float>.Create(32768, 8);
    internal float[] Buffer { get; } = Pool.Rent(length);
    internal Span<float> Samples => Buffer.AsSpan(0, length);

    public void Dispose()
    {
        if (Buffer is not null) Pool.Return(Buffer, clearArray: true);
    }
}
