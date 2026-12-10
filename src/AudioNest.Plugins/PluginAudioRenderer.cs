using AudioNest.Domain;

namespace AudioNest.Plugins;

/// <summary>Preparation-time boundary for rendering one saved plugin instance over stereo PCM.</summary>
public interface IPluginAudioRenderer
{
    /// <summary>Return processed interleaved stereo audio aligned to the input timeline.</summary>
    float[] Render(PluginSpec specification, float[] input, int sampleRate);
}

/// <summary>Offline render; native instances never escape preparation into a live graph.</summary>
public sealed class PluginAudioRenderer(PluginRegistry registry) : IPluginAudioRenderer
{
    /// <summary>Render a private native effect, compensating its latency without extending the input duration.</summary>
    public float[] Render(PluginSpec specification, float[] input, int sampleRate)
    {
        // Missing or disabled registrations pass audio through while project settings remain intact.
        var registration = registry.Find(specification);
        if (registration?.Available != true) return input;

        using var session = new PluginSession(registration, specification);
        var plugin = session.Instance;
        const int block = 1024;
        plugin.Prepare(sampleRate, block);
        var latency = plugin.LatencySamples;
        if (latency < 0 || latency > sampleRate * 60)
            throw new InvalidDataException($"{specification.Name} reports an unsupported latency ({latency} samples).");

        var inputs = plugin.InputChannelCount;
        var outputs = plugin.OutputBuses.First(b => !b.IsAuxiliary).ChannelCount;
        var mainInputs = plugin.InputBuses.First(b => !b.IsAuxiliary).ChannelCount;
        var frames = input.Length / 2;
        var result = new float[input.Length];

        // Render extra zero-input frames, then discard the reported latency from the front.
        // The prepared result retains the original timeline length.
        for (long at = 0; at < (long)frames + latency; at += block)
        {
            var count = (int)Math.Min(block, (long)frames + latency - at);

            // Native buses are planar. Feed main inputs from interleaved stereo,
            // averaging for mono and leaving auxiliary inputs and drain frames silent.
            for (var channel = 0; channel < inputs; channel++)
            {
                var buffer = plugin.GetInput(channel);
                buffer.Clear();
                if (channel >= mainInputs) continue; // unconnected sidechains receive silence
                
                for (var i = 0; i < count && at + i < frames; i++)
                {
                    var index = (int)(at + i) * 2;
                    buffer[i] = mainInputs == 1 ? input[index] * 0.5f + input[index + 1] * 0.5f : input[index + channel];
                }
            }

            plugin.Process(count);
            if (plugin.LatencySamples != latency)
                throw new InvalidDataException($"{specification.Name} changed latency during rendering. Apply its settings again.");

            // Duplicate mono output into stereo and copy only the latency-corrected timeline range.
            var left = plugin.GetOutput(0);
            var right = plugin.GetOutput(outputs == 1 ? 0 : 1);
            for (var i = 0; i < count; i++)
            {
                var destination = at + i - latency;
                if (destination < 0 || destination >= frames) continue;
                if (!float.IsFinite(left[i]) || !float.IsFinite(right[i]))
                    throw new InvalidDataException($"{specification.Name} produced non-finite audio.");
                result[(int)destination * 2] = left[i];
                result[(int)destination * 2 + 1] = right[i];
            }
        }

        return result;
    }
}
