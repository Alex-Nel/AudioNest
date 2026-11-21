using Avalonia;
using PluginUI.Host.Catalog;
using PluginUI.Host.Vst2;

namespace AudioNest.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.FirstOrDefault() == ModuleScanProcess.CommandName)
        {
            Vst2Hosting.Register();
            return ModuleScanProcess.Run(args.Skip(1).ToArray());
        }
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
