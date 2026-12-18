using System.Runtime.InteropServices;
using AudioNest.Audio;

namespace AudioNest.Plugins;

/// <summary>Offline, in-place voice cleanup on the private chain spool, never on source media.</summary>
internal static class RNNoiseRenderer
{
    private const int Rate = 48000;
    private const int Frames = 480; // RNNoise consumes 10 ms of mono, in signed 16-bit amplitude units.
    private const int Samples = Frames * 2;
    private static readonly Lock Initialization = new();
    private static bool _initialized;

    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern int rnnoise_get_frame_size();
    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint rnnoise_create(nint model);
    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern void rnnoise_destroy(nint state);
    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)]
    private static extern float rnnoise_process_frame(nint state, ref float output, ref float input);

    private sealed class Channel : IDisposable
    {
        private readonly float[] _mono = new float[Frames];
        private readonly nint _state;

        public Channel()
        {
            _state = rnnoise_create(0);
            if (_state == 0) throw new InvalidOperationException("Could not initialize RNNoise.");
        }

        public void Process(ReadOnlySpan<float> input, Span<float> output, int channel)
        {
            for (var i = 0; i < Frames; i++) _mono[i] = input[i * 2 + channel] * 32768;
            rnnoise_process_frame(_state, ref _mono[0], ref _mono[0]);
            for (var i = 0; i < Frames; i++) output[i * 2 + channel] = _mono[i] / 32768;
        }

        public void Dispose() => rnnoise_destroy(_state);
    }

    public static void Process(IPluginAudioStream audio, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            // This version builds process-wide FFT tables on its first frame.
            lock (Initialization)
            {
                if (!_initialized)
                {
                    if (rnnoise_get_frame_size() != Frames) throw new InvalidDataException("Incompatible RNNoise frame size.");
                    using var warmup = new Channel();
                    var silence = new float[Samples];
                    warmup.Process(silence, silence, 0);
                    _initialized = true;
                }
            }
            Render(audio, token);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new NotSupportedException("RNNoise is unavailable on this installation. Check the native RNNoise library.", ex);
        }
    }

    private static void Render(IPluginAudioStream audio, CancellationToken token)
    {
        using var left = new Channel();
        using var right = new Channel();
        var rate = audio.SampleRate;
        var toModel = rate == Rate ? null : new RateConverter(rate, Rate);
        var toProject = rate == Rate ? null : new RateConverter(Rate, rate);
        var padding = toModel?.Radius ?? 0;
        var scratchLength = (rate / 100 + 2 * padding + 2) * 2;
        using var scratchBuffer = new OfflineScratch(scratchLength);
        var scratch = scratchBuffer.Buffer;
        // Amortize dispatch over 160 ms of audio. Each channel retains its
        // own recurrent state and writes only its half of the interleaved PCM.
        var batch = OfflineWork.CanSplit && audio.FrameCount >= rate / 5 ? 16 : 1;
        using var inputBuffer = new OfflineScratch(batch * Samples);
        var input = inputBuffer.Buffer;
        using var historyBuffer = new OfflineScratch(3 * Samples);
        var history = historyBuffer.Buffer;
        historyBuffer.Samples.Clear();

        // Compute each boundary directly on the project clock. Non-integral
        // frames per 10 ms (e.g. 22,050 Hz) must not drift over long takes.
        long Start(long block) => block / 100 * rate + block % 100 * rate / 100;
        double Fraction(long block) => block % 100 * rate % 100 / 100d;

        void ReadInput(long block, Span<float> destination)
        {
            token.ThrowIfCancellationRequested();
            var start = Start(block);
            var first = Math.Max(0, start - padding);
            var offset = (int)(first - start + padding);
            scratch.AsSpan(0, scratchLength).Clear();
            if (first < audio.FrameCount)
            {
                var count = (int)Math.Min(audio.FrameCount - first, scratchLength / 2 - offset);
                audio.Read(first, scratch.AsSpan(offset * 2, count * 2), token);
            }
            if (toModel is null) scratch.AsSpan(0, Samples).CopyTo(destination);
            else toModel.Convert(scratch.AsSpan(0, scratchLength), destination, padding + Fraction(block));
        }

        void WriteOutput(long block, ReadOnlySpan<float> processed)
        {
            // RNNoise's overlap-add output is one frame late. Keep a further
            // frame for the centered interpolation filter. This also ensures
            // no read touches already overwritten input, even at 8 kHz.
            history.AsSpan(Samples, 2 * Samples).CopyTo(history);
            var newest = history.AsSpan(2 * Samples, Samples);
            processed.CopyTo(newest);
            if (block == 0) newest.Clear();
            if (block < 2) return;

            var at = Start(block - 2);
            var end = Math.Min(audio.FrameCount, Start(block - 1));
            var output = scratch.AsSpan(0, (int)(end - at) * 2);
            if (toProject is null) history.AsSpan(Samples, output.Length).CopyTo(output);
            else toProject.Convert(history.AsSpan(0, 3 * Samples), output, Frames - Fraction(block - 2) * Rate / rate);
            if (!AudioBlock.WithinCeiling(output, float.MaxValue)) throw new InvalidDataException("RNNoise produced non-finite audio.");
            audio.Write(at, output);
        }

        var count = 0;
        void ProcessChannel(int channel)
        {
            var state = channel == 0 ? left : right;
            for (var i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var block = input.AsSpan(i * Samples, Samples);
                state.Process(block, block, channel);
            }
        }

        // Two additional model blocks flush the latency and interpolation tail.
        Action<int> process = ProcessChannel;
        var blocks = audio.FrameCount / rate * 100 + (audio.FrameCount % rate * 100 + rate - 1) / rate + 2;
        for (long first = 0; first < blocks; first += batch)
        {
            count = (int)Math.Min(batch, blocks - first);
            for (var i = 0; i < count; i++) ReadInput(first + i, input.AsSpan(i * Samples, Samples));
            if (batch == 1)
            {
                ProcessChannel(0);
                ProcessChannel(1);
            }
            else OfflineWork.Run(2, process, token);

            for (var i = 0; i < count; i++) WriteOutput(first + i, input.AsSpan(i * Samples, Samples));
        }
    }

    // Windowed sinc with a low-pass cutoff at the lower Nyquist frequency.
    // Tables and overlapping input windows are bounded independently of duration.
    private sealed class RateConverter
    {
        private const int Phases = 256;
        private readonly float[] _weights;
        private readonly double _step;
        public int Radius { get; }

        public RateConverter(int source, int target)
        {
            _step = (double)source / target;
            var cutoff = Math.Min(1, 1 / _step);
            Radius = (int)Math.Ceiling(12 / cutoff);
            _weights = new float[(Phases + 1) * Radius * 2];
            for (var phase = 0; phase <= Phases; phase++)
            {
                var taps = _weights.AsSpan(phase * Radius * 2, Radius * 2);
                double sum = 0;
                for (var i = 0; i < taps.Length; i++)
                {
                    var x = Math.PI * (i - Radius + 1 - (double)phase / Phases);
                    var sinc = x == 0 ? cutoff : Math.Sin(x * cutoff) / x;
                    sum += taps[i] = (float)(sinc * (0.5 + 0.5 * Math.Cos(x / Radius)));
                }
                for (var i = 0; i < taps.Length; i++) taps[i] /= (float)sum;
            }
        }

        public void Convert(ReadOnlySpan<float> input, Span<float> output, double start)
        {
            for (var frame = 0; frame < output.Length / 2; frame++)
            {
                var position = start + frame * _step;
                var center = (int)position;
                var phase = (int)Math.Round((position - center) * Phases);
                var taps = _weights.AsSpan(phase * Radius * 2, Radius * 2);
                var samples = input.Slice((center - Radius + 1) * 2, taps.Length * 2);
                double left = 0, right = 0;
                for (var i = 0; i < taps.Length; i++)
                {
                    left += taps[i] * samples[2 * i];
                    right += taps[i] * samples[2 * i + 1];
                }
                output[2 * frame] = (float)left;
                output[2 * frame + 1] = (float)right;
            }
        }
    }
}
