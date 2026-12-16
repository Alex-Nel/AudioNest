namespace AudioNest.Audio;

/// <summary>A private batch held until the project and its graph can be published together.</summary>
public sealed class StagedMedia : IDisposable
{
    private readonly Dictionary<Guid, AudioBuffer> _buffers;
    private readonly IDisposable _borrowed;
    private readonly List<AudioBuffer> _decoded = [];

    /// <summary>Lease reusable variants without taking over their original ownership.</summary>
    public StagedMedia(IEnumerable<KeyValuePair<Guid, AudioBuffer>> variants)
    {
        _buffers = variants.ToDictionary();

        // Pin the reuse snapshot before the first await. Replacing the live
        // library must not close files underneath an in-flight conversion.
        _borrowed = AudioBuffer.Retain(_buffers.Values);
    }

    public IReadOnlyDictionary<Guid, AudioBuffer> Buffers => _buffers;

    internal void AddDecoded(Guid id, AudioBuffer buffer)
    {
        _decoded.Add(buffer);
        _buffers.Add(id, buffer);
    }

    public void Dispose()
    {
        // Only fresh decodes transferred their initial ownership to this batch.
        _borrowed.Dispose();
        foreach (var buffer in _decoded) buffer.Dispose();
    }
}
