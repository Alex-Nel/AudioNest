using AudioNest.Domain;
using AudioNest.Plugins;
using PluginUI.Host;
using PluginUI.Host.Catalog;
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
