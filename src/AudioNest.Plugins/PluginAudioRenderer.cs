using AudioNest.Domain;
using AudioNest.Audio;
using PluginUI.Host;

namespace AudioNest.Plugins;

/// <summary>Preparation-time boundary for rendering one saved plugin instance over stereo PCM.</summary>
public interface IPluginAudioRenderer
{
    /// <summary>Process private interleaved stereo working media in timeline order.</summary>
    void Process(PluginSpec specification, IPluginAudioStream audio);
}

/// <summary>Offline render; native instances never escape preparation into a live graph.</summary>
public sealed class PluginAudioRenderer(PluginRegistry registry) : IPluginAudioRenderer
{
    internal PluginRegistry Registry => registry;

    /// <summary>Render a private native effect, compensating its latency without extending the input duration.</summary>
    public float[] Render(PluginSpec specification, float[] input, int sampleRate)
    {
        // Missing or disabled registrations pass audio through while project settings remain intact.
        var registration = registry.Find(specification);
        if (registration?.Available != true) return input;
        var result = (float[])input.Clone();
        Process(registration, specification, new PluginAudioStream(result, sampleRate));
        return result;
    }

    public void Process(PluginSpec specification, IPluginAudioStream audio)
    {
        if (registry.Find(specification) is { Available: true } registration)
            Process(registration, specification, audio);
    }

    private static void Process(PluginRegistration registration, PluginSpec specification, IPluginAudioStream audio)
    {
        // Separate draft/session caches can prepare at the same time. Never
        // overlap an ordinary serial render with a parallel native batch.
        NativeBakeBatch.EnterRender(audio is SpoolAudioStream spool ? spool.Token : default);
        try
        {
            using var session = new PluginSession(registration, specification);
            RenderInstance(session.Instance, specification, audio);
        }
        finally { NativeBakeBatch.Exit(); }
    }

    internal static void RenderInstance(PluginInstance plugin, PluginSpec specification, IPluginAudioStream audio,
        Action? prepared = null)
    {
        const int block = AudioBlock.Frames;
        var sampleRate = audio.SampleRate;
        plugin.Prepare(sampleRate, block);
        var latency = plugin.LatencySamples;
        if (latency < 0 || latency > sampleRate * 60)
            throw new InvalidDataException($"{specification.Name} reports an unsupported latency ({latency} samples).");
        prepared?.Invoke();

        var inputs = plugin.InputChannelCount;
        var outputs = plugin.OutputBuses.First(b => !b.IsAuxiliary).ChannelCount;
        var mainInputs = plugin.InputBuses.First(b => !b.IsAuxiliary).ChannelCount;
        var frames = audio.FrameCount;
        using var rental = new OfflineScratch(block * 2);
        var scratch = rental.Samples;
        var end = checked(frames + latency);

        // Render extra zero-input frames, then discard the reported latency from the front.
        // The prepared result retains the original timeline length.
        for (long at = 0; at < end; at += block)
        {
            // Latency drain blocks can have neither a read nor a write.
            if (audio is SpoolAudioStream spool) spool.Token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(block, end - at);
            var available = (int)Math.Clamp(frames - at, 0, count);
            if (available > 0) audio.Read(at, scratch[..(available * 2)]);

            // Native buses are planar. Feed main inputs from interleaved stereo,
            // averaging for mono and leaving auxiliary inputs and drain frames silent.
            for (var channel = 0; channel < inputs; channel++)
            {
                var buffer = plugin.GetInput(channel);
                buffer.Clear();
                // Unconnected sidechains receive silence.
                if (channel >= mainInputs) continue;

                for (var i = 0; i < available; i++)
                {
                    var index = i * 2;
                    buffer[i] = mainInputs == 1 ? scratch[index] * 0.5f + scratch[index + 1] * 0.5f : scratch[index + channel];
                }
            }

            plugin.Process(count);
            if (plugin.LatencySamples != latency)
                throw new InvalidDataException($"{specification.Name} changed latency during rendering. Apply its settings again.");

            // Duplicate mono output into stereo and copy only the latency-corrected timeline range.
            var left = plugin.GetOutput(0);
            var right = plugin.GetOutput(outputs == 1 ? 0 : 1);
            var skip = (int)Math.Clamp(latency - at, 0, count);
            for (var i = skip; i < count; i++)
            {
                if (!float.IsFinite(left[i]) || !float.IsFinite(right[i]))
                    throw new InvalidDataException($"{specification.Name} produced non-finite audio.");
                scratch[(i - skip) * 2] = left[i];
                scratch[(i - skip) * 2 + 1] = right[i];
            }
            // Nonnegative latency means output only overwrites frames already read.
            if (skip < count) audio.Write(at + skip - latency, scratch[..((count - skip) * 2)]);
        }
    }
}
