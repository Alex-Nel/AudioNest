using System.Diagnostics;
using AudioNest.Audio;

namespace AudioNest.Plugins;

public sealed partial class PluginRegistry
{
    public const string CompatibilityCommand = "--test-vst-parallel";
    // A plugin calling exit(0) during initialization must never count as a pass.
    private const int Compatible = 73;
    public static bool ParallelSupported => !OperatingSystem.IsMacOS() && OfflineWork.Width > 1;

    /// <summary>Opt-in test in a disposable host. Never probe unverified code in the editor.</summary>
    public async Task<bool> TestParallelAsync(PluginRegistration entry, string executable, string[] prefix,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ParallelSupported || !entry.Available || entry.ParallelMode != PluginParallelMode.Automatic ||
            !_entries.Contains(entry) || entry.BinaryStamp() is not { } stamp)
            throw new InvalidOperationException("Select an available plugin in Automatic mode.");

        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in prefix) start.ArgumentList.Add(arg);
        start.ArgumentList.Add(CompatibilityCommand);
        start.ArgumentList.Add(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        start.ArgumentList.Add(entry.Key);
        start.ArgumentList.Add(stamp);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start the plugin test.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var passed = false;
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            passed = process.ExitCode == Compatible && stamp == entry.BinaryStamp();
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            token.ThrowIfCancellationRequested();
        }

        token.ThrowIfCancellationRequested();
        ChangeScheduling(entry, entry with { VerifiedBinary = passed ? stamp : null });
        return passed;
    }

    /// <summary>Helper entry point. Resolve only a local registration, using synthetic audio.</summary>
    public static int RunCompatibilityTest(string directory, string key, string stamp)
    {
        try
        {
            var registry = new PluginRegistry(directory);
            var entry = registry.Entries.SingleOrDefault(e => e.Key == key);
            if (!ParallelSupported || registry.LoadError is not null || entry is not { Available: true } ||
                stamp != entry.BinaryStamp()) return 1;

            const int rate = 48000;
            var spec = entry.Specification;
            using (var session = new PluginSession(entry, spec))
                spec = spec with { State = session.CaptureState() };

            // Different input per instance helps detect shared state. Include
            // a partial final block and exercise the real latency compensation.
            var count = OfflineWork.Width;
            var serial = new PluginAudioRenderer(registry);
            var inputs = new float[count][];
            var expected = new float[count][];
            for (var i = 0; i < count; i++)
            {
                var data = inputs[i] = new float[(rate + 37) * 2];
                for (var j = 0; j < data.Length; j++) data[j] = .25f * MathF.Sin(j * (.01f + i * .007f));
                expected[i] = serial.Render(spec, data, rate);
                if (!expected[i].Any(sample => sample != 0)) return 1;
            }

            // Require all private instances to coexist before DSP starts.
            using var ready = new Barrier(count);
            var batch = new NativeBakeBatch(new Dictionary<string, PluginRegistration> { [key] = entry }, () =>
            {
                if (!ready.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            });
            batch.Run(count, i =>
            {
                batch.Process(spec, new PluginAudioStream(inputs[i], rate));
                if (!inputs[i].AsSpan().SequenceEqual(expected[i])) throw new InvalidDataException();
            }, default);
            return Compatible;
        }
        catch (Exception) { return 1; }
    }
}
