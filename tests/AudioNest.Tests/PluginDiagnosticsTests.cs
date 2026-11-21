using AudioNest.Plugins;
using PluginUI.Host;
using PluginUI.Host.Catalog;
using Xunit;

namespace AudioNest.Tests;

public sealed class PluginDiagnosticsTests
{
    [Theory]
    [InlineData(@"C:\Plugins\Vendor\effect.dll")]
    [InlineData(@"D:\Host\Plugins\FX\effect.dll")]
    [InlineData("/home/user/.vst3/effect.vst3")]
    public void FailedScansUseTheSameGuidanceRegardlessOfPluginNameOrLocation(string path)
    {
        const string error = "'effect.dll' did not create its plug-in.";
        var registration = new PluginRegistration(new PluginDescription
        {
            Path = path,
            Name = "Effect",
            Format = PluginFormat.Vst2,
            Status = PluginStatus.Failed,
            Error = error
        }, false);
        Assert.Equal(PluginDiagnostics.Failure(error), registration.Status);
        Assert.Contains("standalone VST effect", registration.Status);
        Assert.Contains("platform and architecture", registration.Status);
        Assert.Contains("original host", registration.Status);
        Assert.Contains(error, registration.Status);
        Assert.DoesNotContain("http", registration.Status);
        Assert.DoesNotContain("\n", registration.ToString());
        Assert.False(registration.Supported);
        Assert.False(registration.Available);
        Assert.Equal(registration.Status, PluginDiagnostics.Failure(registration.Status));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingTechnicalDetailsStillGiveGenericGuidance(string? detail)
    {
        var message = PluginDiagnostics.Failure(detail);
        Assert.Contains("Unable to load this plugin", message);
        Assert.DoesNotContain("Scanner detail:", message);
    }

    [Fact]
    public void OldEmbeddedGuidanceIsReplacedWithoutLosingTheUnderlyingError()
    {
        const string detail = "'effect.dll' did not create its plug-in.";
        var message = PluginDiagnostics.Failure($"Outdated product-specific guidance with an external link\nScanner detail: {detail}");
        Assert.DoesNotContain("Outdated", message);
        Assert.DoesNotContain("external link", message);
        Assert.EndsWith(detail, message);
        Assert.Equal(message, PluginDiagnostics.Failure(message));
    }

    [Fact]
    public void SuccessfulScansAreNotRejectedBasedOnPluginLocation()
    {
        var registration = new PluginRegistration(new PluginDescription
        {
            Path = @"C:\Host\Plugins\FX\effect.dll",
            ClassId = "123",
            Name = "Valid effect",
            Category = "Effect",
            InputChannels = 2,
            OutputChannels = 2
        });
        Assert.True(registration.Supported);
        Assert.DoesNotContain("Unable to load", registration.Status);
    }
}
