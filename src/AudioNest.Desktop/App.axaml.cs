using AudioNest.Application;
using AudioNest.Hardware;
using AudioNest.Hardware.SoundFlow;
using AudioNest.Persistence;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;

namespace AudioNest.Desktop;

public partial class App : Avalonia.Application
{
    private ServiceProvider? _services;
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    /// <summary>Build desktop services and release them when the application exits.</summary>
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Explicit factories keep the composition root easy to audit and AOT-friendly.
            var services = new ServiceCollection();
            services.AddSingleton<IAudioBackend>(_ => new SoundFlowBackend());
            services.AddSingleton<IProjectStore>(_ => new JsonProjectStore());
            services.AddSingleton(_ => new AudioDeviceSettingsStore(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioNest", "Settings")));
            services.AddSingleton(_ => new ProjectSession());
            services.AddSingleton(p => DesktopAudio.Create(p.GetRequiredService<IAudioBackend>()));
            services.AddSingleton(p => new MainViewModel(
                p.GetRequiredService<ProjectSession>(), p.GetRequiredService<DesktopAudio>(),
                p.GetRequiredService<IProjectStore>(), audioDevices: p.GetRequiredService<AudioDeviceSettingsStore>()));
            _services = services.BuildServiceProvider();
            var vm = _services.GetRequiredService<MainViewModel>();
            var window = new MainWindow(vm);
            desktop.MainWindow = window;
            window.Opened += async (_, _) =>
            {
                try
                {
                    var takes = await Task.Run(() => TakeRecovery.Recover(DesktopAudio.DefaultWorkspace));
                    if (window.IsVisible && takes.Count > 0) await window.ShowRecoveredTakesAsync(takes);
                }
                catch (Exception error) { if (window.IsVisible) vm.ReportError(error); }
            };
            // Dispose session/transport/backend services only after the desktop lifetime ends.
            desktop.Exit += (_, _) => _services.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
