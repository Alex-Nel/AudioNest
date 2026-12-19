using AudioNest.Hardware;

namespace AudioNest.Audio;

internal static class StreamingDecoder
{
    private const int Block = 8192;

    internal static AudioBuffer Decode(IAudioDecoderFactory factory, AudioStorage storage, string path,
        PcmFormat target, CancellationToken token, IProgress<long>? progress, AudioCache.Candidate? candidate = null)
    {
        token.ThrowIfCancellationRequested();
        target.Validate();
        using var decoder = factory.OpenDecoder(path, target);
        var source = decoder.Format;
        source.Validate();
        using var inputBuffer = new OfflineScratch(Block * source.Channels);
        var input = inputBuffer.Samples;
        // A matching decoder can append directly from its input block.
        using var conversion = source == target ? default : new OfflineScratch(Block * target.Channels);
        var converted = conversion.Samples;
        using var result = new AudioSpool(storage, target, 0, candidate);
        // SoundFlow maps both *endpoints*, so the fallback ratio depends on the
        // actual decoded length. Spool the native rate once, never seek a codec.
        using var native = source.SampleRate == target.SampleRate ? null : storage.Create(source);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var frames = decoder.Read(input, token);
            if (frames == 0) break;
            if ((uint)frames > Block) throw new InvalidDataException("Invalid decoder frame count.");
            var data = input[..(frames * source.Channels)];
            if (native is not null)
            {
                if (!AudioBlock.WithinCeiling(data, float.MaxValue))
                    throw new InvalidDataException("Decoder produced non-finite samples.");
                native.Append(data);
            }
            else if (source.Channels == target.Channels) result.Append(data);
            else
            {
                for (var i = 0; i < frames; i++)
                    Store(converted, i, target.Channels, data[i * source.Channels], data[(i + 1) * source.Channels - 1]);
                result.Append(converted[..(frames * target.Channels)]);
            }
            progress?.Report((native ?? result).FrameCount);
        }
        if (native is not null) Resample(native, source, result, target, converted, token);
        return result.Complete(token);
    }

    private static void Store(Span<float> output, int frame, int channels, float left, float right)
    {
        if (channels == 1) output[frame] = left * 0.5f + right * 0.5f;
        else
        {
            output[frame * 2] = left;
            output[frame * 2 + 1] = right;
        }
    }

    private static void Resample(AudioSpool native, PcmFormat source, AudioSpool result, PcmFormat target,
        Span<float> output, CancellationToken token)
    {
        var length = checked((long)((Int128)native.FrameCount * target.SampleRate / source.SampleRate));
        result.Preflight(length);
        var ratio = length <= 1 ? 0 : (double)(native.FrameCount - 1) / (length - 1);
        var channels = source.Channels;
        using var rental = new OfflineScratch((Block + 1) * channels);
        var window = rental.Buffer;
        long first = -Block;
        for (long at = 0; at < length;)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(Block, length - at);
            for (var i = 0; i < count; i++)
            {
                var position = (at + i) * ratio;
                var frame = Math.Min((long)position, native.FrameCount - 1);
                var fraction = position - frame;
                if (frame - first >= Block)
                {
                    first = frame;
                    var read = (int)Math.Min(Block + 1, native.FrameCount - frame);
                    native.Read(frame, window.AsSpan(0, read * channels), token);
                }
                var a = (int)(frame - first) * channels;
                var b = frame == native.FrameCount - 1 ? a : a + channels;
                float Sample(int ch) => (float)(window[a + ch] + fraction * (window[b + ch] - window[a + ch]));
                Store(output, i, target.Channels, Sample(0), Sample(channels - 1));
            }
            result.Append(output[..(count * target.Channels)]);
            at += count;
        }
    }
}
