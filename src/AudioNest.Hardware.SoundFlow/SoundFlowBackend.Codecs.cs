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
            var ffmpeg = extension is "aac" or "ogg" or "m4a" or "oga";
            var decoder = ffmpeg
                ? new FFmpegCodecFactory().CreateDecoder(stream, extension == "oga" ? "ogg" : extension, Convert(preferredFormat))
                    ?? throw new NotSupportedException("Unsupported audio format.")
                : Engine.CreateDecoder(stream, out _, Convert(preferredFormat));
            if (decoder.Channels is < 1 or > 2 || decoder.SampleRate <= 0)
            {
                decoder.Dispose();
                throw new NotSupportedException("Only mono and stereo sources are currently supported.");
            }
            return new FileDecoder(stream, decoder);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private sealed class FileDecoder(FileStream stream, ISoundDecoder decoder) : IAudioFileDecoder
    {
        public PcmFormat Format { get; } = new(decoder.SampleRate, decoder.Channels);
        private float? _carry;

        public int Read(Span<float> destination, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (destination.IsEmpty || destination.Length % Format.Channels != 0)
                throw new ArgumentException("Provide a nonempty buffer of complete frames.", nameof(destination));
            var count = decoder.Decode(destination);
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
            return count / Format.Channels;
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
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        try
        {
            if (fileFormat == AudioFileFormat.Aac) return new AacFileEncoder(stream, format);
            var encoder = new FFmpegCodecFactory().CreateEncoder(stream, AudioFileType.For(fileFormat).Extension, Convert(format))
                ?? throw new NotSupportedException("Encoder is not available.");
            return new FileEncoder(stream, encoder);
        }

        // The file stream must be closed if encoder construction does not succeed.
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    // Encoding must be finalized before flushing the file: compressed codecs buffer trailing frames.
    private sealed class FileEncoder(FileStream stream, ISoundEncoder encoder) : IAudioFileEncoder
    {
        /// <summary>Require the codec to consume every interleaved sample in a block.</summary>
        public void Write(Span<float> samples)
        {
            if (encoder.Encode(samples) != samples.Length) throw new IOException("Encoder did not consume the entire audio block.");
        }

        /// <summary>Finalize buffered codec frames before flushing and closing the file.</summary>
        public void Dispose()
        {
            try
            {
                encoder.Dispose();
                stream.Flush(true);
            }
            finally { stream.Dispose(); }
        }
    }
}
