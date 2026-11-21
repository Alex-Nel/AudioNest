using AudioNest.Plugins;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using PluginUI.Host.Catalog;

namespace AudioNest.Desktop;

public sealed class PluginManagerWindow : Window
{
    private readonly PluginRegistry _registry;
    private readonly ListBox _list = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _details = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _toggle = new() { Content = "Enable / disable" };
    private readonly Button _remove = new() { Content = "Remove" };
    private readonly Button _cancel = new() { Content = "Cancel scan", IsVisible = false };
    private readonly List<Button> _scanButtons = [];
    private CancellationTokenSource? _scan;
    public PluginManagerWindow(PluginRegistry registry)
    {
        _registry = registry;
        Title = "Plugin manager";
        Width = 850; Height = 580; MinWidth = 620; MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        void Button(string title, Func<Task> action)
        {
            var button = new Button { Content = title, Margin = new Thickness(0, 0, 8, 8) };
            button.Click += async (_, _) =>
            {
                try { await action(); }
                catch (Exception ex) { _status.Text = ex.Message; }
            };
            actions.Children.Add(button);
            _scanButtons.Add(button);
        }
        Button("Add files…", async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Register installed VST plugins",
                AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("VST plugins") { Patterns = ["*.vst3", "*.dll", "*.so", "*.vst"] }]
            });
            await ScanAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>());
        });
        Button("Add folder / bundle…", async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Scan plugin folder or select a .vst3 bundle",
                AllowMultiple = true
            });
            await ScanAsync(folders.Select(f => f.TryGetLocalPath()).OfType<string>());
        });
        Button("Scan standard folders", () => ScanAsync(HostSettings.DefaultFolders().Where(Directory.Exists)));
        Button("Rescan registered", () => ScanAsync(_registry.Entries.Select(e => e.Description.Path).Distinct().ToArray()));
        _toggle.Click += (_, _) => Change(entry => _registry.SetEnabled(entry, !entry.Enabled));
        _remove.Click += (_, _) => Change(_registry.Remove);
        _cancel.Click += (_, _) => { _scan?.Cancel(); _status.Text = "Cancelling after the current module finishes…"; };
        var close = new Button { Content = "Close" };
        close.Click += (_, _) => Close();
        var bottom = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _toggle, _remove, _cancel, close } };
        var grid = new Grid { Margin = new Thickness(18), RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto,Auto") };
        grid.Children.Add(new TextBlock
        {
            Text = "Plugins stay in their installed locations. Scans run in separate processes. Only same-architecture mono/stereo effects are enabled.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        Grid.SetRow(actions, 1); grid.Children.Add(actions);
        Grid.SetRow(_list, 2); grid.Children.Add(_list);
        _details.Margin = new Thickness(0, 8);
        Grid.SetRow(_details, 3); grid.Children.Add(_details);
        _status.Margin = new Thickness(0, 8);
        Grid.SetRow(_status, 4); grid.Children.Add(_status);
        Grid.SetRow(bottom, 5); grid.Children.Add(bottom);
        Content = grid;
        _list.SelectionChanged += (_, _) => RefreshSelection();
        Closing += (_, e) =>
        {
            if (_scan is null) return;
            e.Cancel = true;
            _scan.Cancel();
            _status.Text = "Cancelling scan; close once the current module finishes.";
        };
        Refresh();
        _status.Text = registry.LoadError ?? "Add plugin files, scan a folder, or scan standard installation folders. Remove only unregisters a plugin.";
    }
    private void Change(Action<PluginRegistration> action)
    {
        if (_scan is not null || _list.SelectedItem is not PluginRegistration entry) return;
        try { action(entry); Refresh(); }
        catch (Exception ex) { _status.Text = ex.Message; }
    }
    private void Refresh()
    {
        var key = (_list.SelectedItem as PluginRegistration)?.Key;
        var entries = _registry.Entries.OrderBy(e => e.Description.Name).ToArray();
        _list.ItemsSource = entries;
        _list.SelectedItem = entries.FirstOrDefault(e => e.Key == key);
        RefreshSelection();
    }
    private void RefreshSelection()
    {
        var entry = _list.SelectedItem as PluginRegistration;
        _toggle.IsEnabled = _scan is null && entry?.Supported == true;
        _toggle.Content = entry?.Enabled == true ? "Disable" : "Enable";
        _remove.IsEnabled = _scan is null && entry is not null;
        _details.Text = entry is null ? "" : $"{entry.Description.Path}\n{entry.Status}";
    }
    private async Task ScanAsync(IEnumerable<string> paths)
    {
        var selected = paths.ToArray();
        if (selected.Length == 0 || _scan is not null) return;
        using var cancellation = new CancellationTokenSource();
        _scan = cancellation;
        foreach (var button in _scanButtons) button.IsEnabled = false;
        _cancel.IsVisible = true;
        RefreshSelection();
        try
        {
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the plugin scanner.");
            var prefix = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? new[] { Path.Combine(AppContext.BaseDirectory, "AudioNest.Desktop.dll") } : [];
            var scanner = PluginRegistry.CreateScanner(executable, prefix);
            var progress = new Progress<string>(path => _status.Text = $"Scanning {path}");
            var found = await Task.Run(() => PluginRegistry.Scan(selected, scanner, progress, cancellation.Token));
            _registry.Merge(found);
            var failed = found.Count(p => p.Status != PluginStatus.Ok);
            _status.Text = $"Scan results: {found.Count} entries, {failed} failed/unavailable; {_registry.EnabledEffects.Count()} enabled effects. Select a row for details.";
        }
        catch (OperationCanceledException) { _status.Text = "Scan cancelled. Previous registrations retained."; }
        catch (Exception ex) { _status.Text = $"Scan failed: {ex.Message}"; }
        finally
        {
            _scan = null;
            foreach (var button in _scanButtons) button.IsEnabled = true;
            _cancel.IsVisible = false;
            Refresh();
        }
    }
}
