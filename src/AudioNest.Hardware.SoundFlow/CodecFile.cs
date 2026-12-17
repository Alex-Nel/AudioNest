namespace AudioNest.Hardware.SoundFlow;

// Both native adapters catch managed stream exceptions at the callback boundary
// and can return zero bytes as if at EOF. Preserve the first failure through flush.
internal sealed class CodecFile(Stream inner, string? directory = null) : Stream
{
    private const int Interval = 8 << 20;
    private long _untilCheck;
    private IOException? _failure;

    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() => inner.Flush();
    public override void SetLength(long value) => inner.SetLength(value);
    public override long Seek(long offset, SeekOrigin origin)
    {
        // FFmpeg can request the stream size through the seek callback. This is
        // a query, not a seek, and both the result and offsets must stay 64-bit.
        const int size = 0x10000, force = 0x20000;
        var whence = (int)origin & ~force;
        try { return whence == size ? inner.Length : inner.Seek(offset, (SeekOrigin)whence); }
        catch (IOException error) { _failure ??= error; throw; }
    }

    public void Check()
    {
        if (_failure is not null) throw new IOException($"Audio file I/O failed: {_failure.Message}", _failure);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        try { return inner.Read(buffer); }
        catch (IOException error) { _failure ??= error; throw; }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Check();
        try
        {
            if (directory is not null && _untilCheck < buffer.Length)
            {
                _untilCheck = Math.Max(Interval, buffer.Length);
                AudioDiskSpace.Require(directory, _untilCheck, "compressed audio export");
            }
            inner.Write(buffer);
            _untilCheck -= buffer.Length;
        }
        catch (IOException error) { _failure ??= error; throw; }
    }
}
