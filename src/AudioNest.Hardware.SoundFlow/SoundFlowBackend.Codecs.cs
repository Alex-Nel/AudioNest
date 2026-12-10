using AudioNest.Hardware;
using SoundFlow.Codecs.FFMpeg;
using SoundFlow.Interfaces;
using SoundFlow.Utils;

namespace AudioNest.Hardware.SoundFlow;

// Decoding produces project-format, interleaved float PCM. No codec object escapes this adapter.
public sealed partial class SoundFlowBackend
{
    /// <summary>Decode source media into bounded, target-format interleaved float PCM.</summary>
    public DecodedAudio Decode(string path, PcmFormat targetFormat, CancellationToken cancellationToken = default)
    {
        using var stream = File.OpenRead(path);
        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();

        // These containers need FFmpeg; other supported formats use the engine decoder.
        var ffmpeg = extension is "aac" or "ogg" or "m4a" or "oga";
        using var decoder = ffmpeg
            ? new FFmpegCodecFactory().CreateDecoder(stream, extension == "oga" ? "ogg" : extension, Convert(targetFormat))
                ?? throw new NotSupportedException("Unsupported audio format.")
            : Engine.CreateDecoder(stream, out _, Convert(targetFormat));

        if (decoder.Channels is < 1 or > 2 || decoder.SampleRate <= 0)
            throw new NotSupportedException("Only mono and stereo sources are currently supported.");

        // RAM decoding is deliberately bounded; cancellation is checked between decoder blocks.
        var samples = new List<float>();
        var block = new float[8192 * decoder.Channels];
        var limit = checked(decoder.SampleRate * decoder.Channels * MaximumAssetSeconds);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = decoder.Decode(block);
            if (count == 0) break;
            if (count < 0 || count > block.Length) throw new InvalidDataException("Decoder returned an invalid sample count.");
            if (samples.Count > limit - count)
                throw new NotSupportedException("The MVP supports up to 10 minutes per imported audio file.");

            for (var i = 0; i < count; i++) samples.Add(block[i]);
        }

        if (samples.Count == 0) throw new InvalidDataException("The file contains no decodable audio.");

        // Normalize rate before channel conversion; mono is duplicated, stereo is averaged.
        var data = samples.ToArray();
        if (decoder.SampleRate != targetFormat.SampleRate)
            data = MathHelper.ResampleLinear(data, decoder.Channels, decoder.SampleRate, targetFormat.SampleRate);

        if (decoder.Channels != targetFormat.Channels)
        {
            // Duplicate a mono frame for stereo, or average the two source channels for mono.
            var converted = new float[data.Length / decoder.Channels * targetFormat.Channels];
            for (var frame = 0; frame < data.Length / decoder.Channels; frame++)
                for (var ch = 0; ch < targetFormat.Channels; ch++)
                    converted[frame * targetFormat.Channels + ch] = decoder.Channels == 1 ? data[frame]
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
