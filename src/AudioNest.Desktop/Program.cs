using Avalonia;
using AudioNest.Plugins;
using PluginUI.Host.Catalog;
using PluginUI.Host.Vst2;

namespace AudioNest.Desktop;

internal static class Program
{
    /// <summary>Start either the isolated plugin scanner or the desktop application.</summary>
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [PluginRegistry.CompatibilityCommand, var directory, var key, var stamp])
            return PluginRegistry.RunCompatibilityTest(directory, key, stamp);

        // The scanner launches this executable in helper mode; do not start UI or audio devices there.
        if (args.FirstOrDefault() == ModuleScanProcess.CommandName)
        {
            Vst2Hosting.Register();
            return ModuleScanProcess.Run(args.Skip(1).ToArray());
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Configure the Avalonia application with platform services and tracing.</summary>
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
