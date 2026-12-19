using System.Diagnostics;
using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Plugins;
using PluginUI.Host;
using PluginUI.Host.Catalog;
using PluginUI.Host.Vst3;
using Xunit;

namespace AudioNest.Tests;

public sealed class NativePluginFactAttribute : FactAttribute
{
    public NativePluginFactAttribute([System.Runtime.CompilerServices.CallerFilePath] string? sourceFilePath = null,
        [System.Runtime.CompilerServices.CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AUDIONEST_VST_FIXTURES")))
            Skip = "Run scripts/Test-NativePlugins.ps1 to build and test native VST 2 / VST 3 fixtures.";
    }
}

public sealed class NativePluginTests
{
    private static string Root => Environment.GetEnvironmentVariable("AUDIONEST_VST_FIXTURES")!;
    private static string Module(bool vst2) => Path.Combine(Root, vst2 ? "vst2/TestVst2.dll" : "vst3/TestGain.vst3");
    private static string Scanner => Environment.GetEnvironmentVariable("AUDIONEST_PLUGIN_SCANNER") ??
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/AudioNest.Desktop/bin/Release/net10.0/AudioNest.Desktop.exe"));
    private static void OnSta(Action action) => ModuleScanProcess.RunOnUserInterfaceThread(action);

    [NativePluginFact]
    [Trait("Category", "NativePlugins")]
    public async Task VerifiedNativeClipAndTrackBatchesMatchSerialWithPrivateState()
    {
        if (!PluginRegistry.ParallelSupported) return;
        using var directory = new TempDirectory();
        var registry = new PluginRegistry(directory.Path);
        registry.Merge(PluginRegistry.Scan([Module(true), Module(false)], PluginRegistry.CreateScanner(Scanner)));
        Assert.Equal(2, registry.EnabledEffects.Count());
        foreach (var entry in registry.EnabledEffects.ToArray())
        {
            Assert.False(entry.AllowsParallel);
            Assert.True(await registry.TestParallelAsync(entry, Scanner, [], default), entry.Description.Name);
        }
        registry = new PluginRegistry(directory.Path);
        Assert.All(registry.EnabledEffects, entry => Assert.True(entry.AllowsParallel));

        OnSta(() =>
        {
            var vst2 = registry.EnabledEffects.Single(e => e.Description.Format == PluginFormat.Vst2);
            var vst3 = registry.EnabledEffects.Single(e => e.Description.Format == PluginFormat.Vst3);
            EffectSpec Gain(PluginRegistration registration, double value)
            {
                var spec = registration.Specification;
                using var session = new PluginSession(registration, spec);
                var plugin = session.Instance;
                plugin.Prepare(48000, 1024);
                plugin.SetParameter(plugin.FindParameter("Gain")!.Id, value);
                for (var i = 0; i < plugin.InputChannelCount; i++) plugin.GetInput(i).Clear();
                plugin.Process(64);
                return new(EffectKind.Plugin, 0, Plugin: spec with { State = session.CaptureState() });
            }

            const int frames = 48017;
            using var source = new AudioBuffer(new DecodedAudio(new(48000, 2),
                Enumerable.Range(0, frames * 2).Select(i => .08f * MathF.Sin(i * .027f)).ToArray()));
            var project = TestProjects.Create(frames);
            var track = project.Tracks[0];
            var clip = track.Clips[0];
            project = project with { Tracks = [.. Enumerable.Range(0, 4).Select(i =>
            {
                var a = Gain(vst2, .25 + .05 * i);
                var b = Gain(vst3, .52 + .02 * i);
                var package = EffectPackages.Apply(new(Guid.NewGuid(), "Pair", "", [a, b]));
                return track with
                {
                    Id = Guid.NewGuid(), Effects = [b, a],
                    Clips = [clip with { Id = Guid.NewGuid(), Start = i * 107, Effects = [package] }]
                };
            })] };

            // One VST3 module entry/exit per parallel phase versus one per
            // instance when any member of the chain must stay serial.
            var loads = new List<int>();
            var exits = new List<int>();
            var oldTrace = Vst3Module.Trace;
            Vst3Module.Trace = step =>
            {
                if (step.StartsWith("module entry")) loads.Add(Environment.CurrentManagedThreadId);
                if (step.StartsWith("unloading the module")) exits.Add(Environment.CurrentManagedThreadId);
            };
            try
            {
                float[] Render(int expectedLoads, bool disk)
                {
                    loads.Clear();
                    exits.Clear();
                    var output = new float[project.Duration * 2];
                    var storage = new AudioStorage(directory.Path, disk ? 0 : 16 << 20);
                    using var root = new PluginRenderCache(new PluginAudioRenderer(registry), registry);
                    using (var cache = root.Fork(storage))
                    {
                        using var plan = cache.Prepare(project, _ => source);
                        plan.Render(0, output);
                        using var reuse = cache.Prepare(project, _ => source);
                        Assert.Equal(8, storage.Reuses);
                    }
                    Assert.Equal(expectedLoads, loads.Count);
                    Assert.Equal(loads, exits);
                    Assert.Equal(0, storage.LiveBuffers);
                    Assert.Equal(0, storage.ResidentBytes);
                    return output;
                }
                registry.SetParallelEnabled(false);
                var reference = Render(8, false);
                Assert.Contains(reference, s => s != 0);
                Assert.True(reference.AsSpan().SequenceEqual(Render(8, true)));
                registry.SetParallelEnabled(true);
                Assert.True(reference.AsSpan().SequenceEqual(Render(2, false)));
                Assert.True(reference.AsSpan().SequenceEqual(Render(2, true)));
                registry.SetParallelMode(vst2, PluginParallelMode.Disabled);
                Assert.True(reference.AsSpan().SequenceEqual(Render(8, false)));
                registry.SetParallelMode(registry.Find(vst2.Specification)!, PluginParallelMode.Enabled);
                Assert.True(reference.AsSpan().SequenceEqual(Render(2, false)));

                // Cancel during module entry, when other lanes can already
                // own instances and private disk spools. Join before cleanup.
                using var cancel = new CancellationTokenSource();
                var trace = Vst3Module.Trace;
                Vst3Module.Trace = step =>
                {
                    trace(step);
                    if (step.StartsWith("module entry")) cancel.Cancel();
                };
                var storage = new AudioStorage(directory.Path, 0);
                using var root = new PluginRenderCache(new PluginAudioRenderer(registry), registry);
                using var cache = root.Fork(storage);
                Assert.ThrowsAny<OperationCanceledException>(() => cache.Prepare(project, _ => source, cancellationToken: cancel.Token));
                Assert.Equal(loads, exits);
                Assert.Equal(0, storage.LiveBuffers);
                Assert.Equal(0, storage.ResidentBytes);
                Assert.False(cache.HasCurrentBakes);
                Vst3Module.Trace = trace;
                Assert.True(reference.AsSpan().SequenceEqual(Render(2, false)));
            }
            finally { Vst3Module.Trace = oldTrace; }
        });
    }

    [NativePluginFact]
    [Trait("Category", "NativePlugins")]
    public void ChangingThirdVoicePackageMatchesFreshNativeRender()
    {
        var output = TestContext.Current.TestOutputHelper;
        OnSta(() =>
        {
            using var temp = new TempDirectory();
            var registry = new PluginRegistry(temp.Path);
            foreach (var vst2 in new[] { true, false })
                registry.Merge(new InProcessModuleScanner().Scan(Module(vst2),
                    vst2 ? PluginFormat.Vst2 : PluginFormat.Vst3, TimeSpan.FromSeconds(30)));

            var plugins = registry.EnabledEffects.Select(r => new EffectSpec(EffectKind.Plugin, 0, Plugin: r.Specification)).ToArray();
            Assert.Equal(2, plugins.Length);
            var noise = BuiltInEffects.Create(EffectKind.RNNoise);
            EffectSpec Voice(int i) => EffectPackages.Apply(new(Guid.NewGuid(), "Voice", "", [noise, plugins[i], plugins[1 - i]]));
            const int frames = 48000 * 15;
            var samples = new float[frames * 2];
            for (var i = 0; i < samples.Length; i++) samples[i] = .2f * MathF.Sin(i * .017f);
            using var source = new AudioBuffer(new DecodedAudio(new(48000, 2), samples));
            var project = TestProjects.Create(frames);
            var row = project.Tracks[0] with { Effects = [Voice(0), Voice(0), Voice(0)] };
            var changed = project with { Tracks = [row with { Effects = row.Effects.SetItem(2, Voice(1)) }] };
            var storage = new AudioStorage(temp.Path);
            using var root = new PluginRenderCache(new PluginAudioRenderer(registry), registry);
            using var cache = root.Fork(storage);
            using (cache.Prepare(project with { Tracks = [row] }, _ => source)) { }
            Assert.InRange(storage.Checkpoints.Count, 1, 4);

            var watch = Stopwatch.StartNew();
            using var reused = cache.Prepare(changed, _ => source);
            var elapsed = watch.Elapsed;
            Assert.Equal(1, storage.Checkpoints.Hits);
            using var cold = root.Fork(storage, AudioPreparation.Transient);
            watch.Restart();
            using var reference = cold.Prepare(changed, _ => source);
            output?.WriteLine($"Third package: {elapsed.TotalMilliseconds:F0} ms cached, {watch.Elapsed.TotalMilliseconds:F0} ms fresh.");
            var actual = new float[samples.Length];
            var expected = new float[samples.Length];
            reused.Render(0, actual);
            reference.Render(0, expected);
            Assert.True(actual.AsSpan().SequenceEqual(expected));
        });
    }

    [NativePluginFact]
    [Trait("Category", "NativePlugins")]
    public void RealModulesScanInChildProcessesAndRejectInvalidBinariesWithoutStoppingTheScan()
    {
        using var directory = new TempDirectory();
        var broken = Path.Combine(directory.Path, "broken.vst3"); File.WriteAllText(broken, "not a plugin");
        Assert.True(File.Exists(Scanner), Scanner);
        var found = PluginRegistry.Scan([broken, Module(true), Module(false)], PluginRegistry.CreateScanner(Scanner));
        Assert.Contains(found, d => d.Path == broken && d.Status == PluginStatus.Failed);
        Assert.Contains(found, d => d.Format == PluginFormat.Vst2 && d.Status == PluginStatus.Ok);
        Assert.Contains(found, d => d.Format == PluginFormat.Vst3 && d.Name == "Test Gain" && d.Status == PluginStatus.Ok);
        var registry = new PluginRegistry(directory.Path);
        registry.Merge(found);
        Assert.Equal(2, registry.EnabledEffects.Count()); // the MIDI-only VST3 class is excluded
    }

    [NativePluginFact]
    [Trait("Category", "NativePlugins")]
    public void NativeVst3LatencyStateAndRepeatedLifetimesProduceAlignedAudio()
    {
        OnSta(() =>
        {
            using var directory = new TempDirectory();
            var registry = new PluginRegistry(directory.Path);
            registry.Merge(new InProcessModuleScanner().Scan(Module(false), PluginFormat.Vst3, TimeSpan.FromSeconds(30)));
            var registration = Assert.Single(registry.EnabledEffects);
            var spec = registration.Specification;
            using (var session = new PluginSession(registration, spec))
            {
                var plugin = session.Instance;
                plugin.Prepare(48000, 1024);
                plugin.SetParameter(plugin.FindParameter("Gain")!.Id, 0.625); // +6 dB
                for (var i = 0; i < plugin.InputChannelCount; i++) plugin.GetInput(i).Clear();
                plugin.Process(64);
                spec = spec with { State = session.CaptureState() };
                Assert.Equal(32, plugin.LatencySamples);
            }
            var input = new float[4096];
            input[0] = 0.25f;
            input[1] = -0.1f;
            input[^2] = 0.125f;
            var renderer = new PluginAudioRenderer(registry);
            for (var iteration = 0; iteration < 3; iteration++)
            {
                var output = renderer.Render(spec, input, iteration == 2 ? 44100 : 48000);
                for (var i = 0; i < input.Length; i++)
                    Assert.Equal(input[i] * (float)Math.Pow(10, 6d / 20), output[i], 5);
            }
            registry.SetEnabled(registration, false);
            Assert.Same(input, renderer.Render(spec, input, 48000));
        });
    }

    [NativePluginFact]
    [Trait("Category", "NativePlugins")]
    public void NativeVst2ChunksRestoreIndependentlyAndEditorCanBeCreatedAndReleased()
    {
        OnSta(() =>
        {
            using var directory = new TempDirectory();
            var registry = new PluginRegistry(directory.Path);
            registry.Merge(new InProcessModuleScanner().Scan(Module(true), PluginFormat.Vst2, TimeSpan.FromSeconds(30)));
            var registration = Assert.Single(registry.EnabledEffects);
            var original = registration.Specification;
            PluginSpec changed;
            using (var session = new PluginSession(registration, original))
            {
                var plugin = session.Instance;
                plugin.Prepare(48000, 1024);
                plugin.SetParameter(plugin.FindParameter("Gain")!.Id, 0.25);
                for (var i = 0; i < plugin.InputChannelCount; i++) plugin.GetInput(i).Clear();
                plugin.Process(64);
                changed = original with { State = session.CaptureState() };
                using var editor = plugin.CreateEditor();
                Assert.NotNull(editor);
                Assert.Equal((300, 200), editor.Size);
                Assert.True(editor.IsPlatformSupported("HWND"));
            }
            using (var session = new PluginSession(registration, changed))
                Assert.Equal(0.25, session.Instance.GetParameter(session.Instance.FindParameter("Gain")!.Id), 5);
            using (var session = new PluginSession(registration, original))
                Assert.Equal(0.5, session.Instance.GetParameter(session.Instance.FindParameter("Gain")!.Id), 5);
            var input = Enumerable.Repeat(0.4f, 512).ToArray();
            var output = new PluginAudioRenderer(registry).Render(changed, input, 48000);
            // This upstream VST2 fixture reports 32 samples but does not implement a delay.
            Assert.All(output.Take(448), s => Assert.Equal(0.2f, s, 5));
            Assert.All(output.Skip(448), s => Assert.Equal(0, s));
        });
    }
}
