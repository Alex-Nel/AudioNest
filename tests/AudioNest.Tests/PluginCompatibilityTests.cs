using System.Reflection;
using System.Reflection.PortableExecutable;
using AudioNest.Plugins;
using Xunit;

namespace AudioNest.Tests;

/// <summary>Small dependency checks that identify architecture blockers before editor tests cascade.</summary>
[Trait("Category", "PluginCompatibility")]
public sealed class PluginCompatibilityTests
{
    [Theory]
    [InlineData("PluginUI.Host")]
    [InlineData("PluginUI.Host.Vst2")]
    public void HostingAssemblyContainsPortableManagedIl(string name)
    {
        // Inspect bytes, not loaded types, so this can diagnose a wrong-architecture DLL on ARM64.
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, name + ".dll"));
        using var reader = new PEReader(stream);
        var headers = reader.PEHeaders;
        Assert.True(reader.HasMetadata, $"{name} must contain managed metadata.");
        Assert.Equal(Machine.I386, headers.CoffHeader.Machine);
        Assert.Equal(PEMagic.PE32, headers.PEHeader!.Magic);
        Assert.NotNull(headers.CorHeader);
        Assert.True(headers.CorHeader!.Flags.HasFlag(CorFlags.ILOnly), $"{name} must be IL-only.");
        Assert.Equal((CorFlags)0, headers.CorHeader.Flags &
            (CorFlags.Requires32Bit | CorFlags.Prefers32Bit | CorFlags.NativeEntryPoint));
    }

    [Fact]
    public void HostingAssembliesLoadAndRegistryStartsWithoutNativePlugins()
    {
        foreach (var name in new[] { "PluginUI.Host", "PluginUI.Host.Vst2" })
        {
            var assembly = Assembly.Load(new AssemblyName(name));
            Assert.Equal(new Version(0, 5, 0, 0), assembly.GetName().Version);
        }

        // Registration exercises the VST 2 startup path that previously failed on ARM64.
        // An empty catalog needs neither an installed plugin nor a physical audio device.
        using var directory = new TempDirectory();
        var registry = new PluginRegistry(directory.Path);
        Assert.Null(registry.LoadError);
        Assert.Empty(registry.Entries);
        Assert.Empty(registry.EnabledEffects);
    }
}
