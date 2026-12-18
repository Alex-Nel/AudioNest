using AudioNest.Hardware;
using SoundFlow.Codecs.FFMpeg;
using SoundFlow.Interfaces;
using SoundFlow.Utils;

namespace AudioNest.Hardware.SoundFlow;

// Decoding produces project-format, interleaved float PCM. No codec object escapes this adapter.
public sealed partial class SoundFlowBackend
{
    public IAudioFileDecoder OpenDecoder(string path, PcmFormat preferredFormat)
    {
        preferredFormat.Validate();
        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var stream = File.OpenRead(path);
        try
        {
            if (extension == "wav" && ExtendedWaveDecoder.TryOpen(stream) is { } wave) return wave;
            var expected = extension == "flac" ? FlacStreamInfo.ExpectedFrames(stream, preferredFormat.SampleRate) : 0;
            var io = new CodecFile(stream);
            var ffmpeg = extension is "aac" or "ogg" or "m4a" or "oga";
            // Serialize native factory setup, then read independent decoders
            // concurrently. Each decoder owns its stream and codec state.
            ISoundDecoder decoder;
            lock (_codecGate)
                decoder = ffmpeg
                    ? new FFmpegCodecFactory().CreateDecoder(io, extension == "oga" ? "ogg" : extension, Convert(preferredFormat))
                        ?? throw new NotSupportedException("Unsupported audio format.")
                    : Engine.CreateDecoder(io, out _, Convert(preferredFormat));
            if (decoder.Channels is < 1 or > 2 || decoder.SampleRate <= 0)
            {
                decoder.Dispose();
                throw new NotSupportedException("Only mono and stereo sources are currently supported.");
            }
            return new FileDecoder(stream, io, decoder, expected);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private sealed class FileDecoder(FileStream stream, CodecFile io, ISoundDecoder decoder, long expected) : IAudioFileDecoder
    {
        public PcmFormat Format { get; } = new(decoder.SampleRate, decoder.Channels);
        private float? _carry;
        private long _frames;

        public int Read(Span<float> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (destination.IsEmpty || destination.Length % Format.Channels != 0)
                throw new ArgumentException("Provide a nonempty buffer of complete frames.", nameof(destination));
            var count = decoder.Decode(destination);
            io.Check();
            if (count < 0 || count > destination.Length)
                throw new InvalidDataException("Decoder returned an invalid sample count.");
            if (_carry is { } first)
            {
                // Keep native requests frame-aligned even after an odd short read.
                if (count == 0) throw new InvalidDataException("Incomplete decoded stereo frame.");
                _carry = count == destination.Length ? destination[--count] : null;
                destination[..count].CopyTo(destination[1..]);
                destination[0] = first;
                count++;
            }
            if (count % Format.Channels != 0)
            {
                _carry = destination[--count];
                if (count == 0) return Read(destination, cancellationToken);
            }
            // SoundFlow Length and Seek use 32-bit sample positions. Count actual
            // native frames instead; random access is provided by the PCM spool.
            var frames = count / Format.Channels;
            _frames = checked(_frames + frames);
            if (expected != 0 && (_frames > expected || (frames == 0 && _frames != expected)))
                throw new InvalidDataException($"Incomplete or inconsistent FLAC: expected {expected} frames, decoded {_frames}.");
            return frames;
        }

        public void Dispose()
        {
            try { decoder.Dispose(); }
            finally { stream.Dispose(); }
        }
    }

    /// <summary>Materialize a bounded RAM asset, preserving the existing whole-file resampling algorithm.</summary>
    public DecodedAudio Decode(string path, PcmFormat targetFormat, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var decoder = OpenDecoder(path, targetFormat);
        var source = decoder.Format;

        // Bound each array in this convenience API, including the resampled
        // intermediate before channel conversion. Streaming imports use OpenDecoder.
        const int maxSamples = (1 << 30) / sizeof(float);
        var samples = new List<float>();
        var block = new float[8192 * source.Channels];
        var maxTargetFrames = maxSamples / Math.Max(source.Channels, targetFormat.Channels);

        while (true)
        {
            var count = decoder.Read(block, cancellationToken) * source.Channels;
            if (count == 0) break;
            var frames = (samples.Count + count) / source.Channels;
            if (samples.Count > maxSamples - count || (long)frames * targetFormat.SampleRate / source.SampleRate > maxTargetFrames)
                throw new NotSupportedException("Decoded audio exceeds the 1 GiB array budget. Use the sequential decoder.");

            samples.AddRange(block.AsSpan(0, count));
        }

        if (samples.Count == 0) throw new InvalidDataException("The file contains no decodable audio.");

        // Normalize rate before channel conversion; mono is duplicated, stereo is averaged.
        var data = samples.ToArray();
        if (source.SampleRate != targetFormat.SampleRate)
            data = MathHelper.ResampleLinear(data, source.Channels, source.SampleRate, targetFormat.SampleRate);

        if (source.Channels != targetFormat.Channels)
        {
            // Duplicate a mono frame for stereo, or average the two source channels for mono.
            var converted = new float[data.Length / source.Channels * targetFormat.Channels];
            for (var frame = 0; frame < data.Length / source.Channels; frame++)
                for (var ch = 0; ch < targetFormat.Channels; ch++)
                    converted[frame * targetFormat.Channels + ch] = source.Channels == 1 ? data[frame]
                        : data[frame * 2] * 0.5f + data[frame * 2 + 1] * 0.5f;
            data = converted;
        }

        return new DecodedAudio(targetFormat, data);
    }

    /// <summary>Create a streaming file encoder, using the ADTS adapter for AAC.</summary>
    public IAudioFileEncoder OpenEncoder(string path, PcmFormat format, AudioFileFormat fileFormat)
    {
        var flac = fileFormat == AudioFileFormat.Flac;
        var stream = new FileStream(path, FileMode.CreateNew, flac ? FileAccess.ReadWrite : FileAccess.Write);
        try
        {
            var io = new CodecFile(stream, Path.GetDirectoryName(stream.Name));
            if (fileFormat == AudioFileFormat.Aac) return new AacFileEncoder(stream, io, format);
            var encoder = new FFmpegCodecFactory().CreateEncoder(io, AudioFileType.For(fileFormat).Extension, Convert(format))
                ?? throw new NotSupportedException("Encoder is not available.");
            return new FileEncoder(stream, io, encoder, format.Channels, flac);
        }

        // The file stream must be closed if encoder construction does not succeed.
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // Encoding must be finalized before flushing the file: compressed codecs buffer trailing frames.
    private sealed class FileEncoder(FileStream stream, CodecFile io, ISoundEncoder encoder, int channels, bool flac) : IAudioFileEncoder
    {
        private long _frames;
        private bool _closed;
        /// <summary>Require the codec to consume every interleaved sample in a block.</summary>
        public void Write(Span<float> samples)
        {
            var next = checked(_frames + samples.Length / channels);
            if (flac) FlacLimits.RequireFrameCount(next);
            var consumed = encoder.Encode(samples);
            io.Check();
            if (consumed != samples.Length) throw new IOException("Encoder did not consume the entire audio block.");
            _frames = next;
        }

        /// <summary>Finalize buffered codec frames before flushing and closing the file.</summary>
        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            try
            {
                encoder.Dispose();
                io.Check();
                if (flac && _frames > 0) FlacStreamInfo.Complete(stream, _frames);
                stream.Flush(true);
            }
            finally { stream.Dispose(); }
        }
    }
}
