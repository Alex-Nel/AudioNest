using AudioNest.Plugins;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using PluginUI.Host.Catalog;

namespace AudioNest.Desktop;

/// <summary>Local catalog management. Scans run in a helper process; removal only unregisters files.</summary>
public sealed class PluginManagerWindow : Window
{
    private readonly PluginRegistry _registry;
    private readonly ListBox _list = new() { Name = "PluginList" };
    private readonly TextBlock _status = new() { Name = "PluginManagerStatus", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _details = new()
    {
        Name = "PluginManagerDetails",
        TextWrapping = TextWrapping.Wrap,
        LineHeight = 18,
        MinHeight = 36,
        Margin = new Thickness(0, 8, 0, 0)
    };
    private readonly Button _toggle = new() { Content = "Enable / disable" };
    private readonly Button _remove = new() { Content = "Remove" };
    private readonly Button _cancel = new() { Content = "Cancel scan", IsVisible = false };
    private readonly List<Button> _scanButtons = [];
    private CancellationTokenSource? _operation;
    private readonly CheckBox _parallel = new() { Name = "ParallelVst", Content = "Parallel VST processing" };
    private readonly ComboBox _mode = new()
    {
        Name = "ParallelMode", ItemsSource = Enum.GetValues<PluginParallelMode>(), MinWidth = 120,
        PlaceholderText = "Select plugin"
    };
    private readonly Button _test = new() { Content = "Test compatibility", Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBlock _hint = new() { Name = "ParallelHint", TextWrapping = TextWrapping.Wrap, MinHeight = 36 };
    private bool _updating;

    /// <summary>Compose catalog controls and scanner actions without touching plugin files.</summary>
    public PluginManagerWindow(PluginRegistry registry)
    {
        _registry = registry;
        Title = "Plugin manager";
        Width = 850;
        Height = 670;
        MinWidth = 620;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        _list.ItemTemplate = new FuncDataTemplate<PluginRegistration>((entry, _) =>
        {
            var identity = new TextBlock
            {
                Text = entry is null ? "" : $"{entry.Description.Name} · {entry.Description.Format} · {entry.Description.Vendor}",
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            identity.Classes.Add("pluginIdentity");
            var status = new TextBlock
            {
                Text = entry is null ? "" : ListStatus(entry),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            status.Classes.Add("pluginStatus");
            var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,140"), ColumnSpacing = 12 };
            columns.Children.Add(identity); Grid.SetColumn(status, 1); columns.Children.Add(status);
            var row = new Border { Child = columns, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(12, 8) };
            row.Classes.Add("pluginListRow");
            row[!Border.BorderBrushProperty] = new DynamicResourceExtension("EditorBorder");
            return row;
        });
        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Setter(PaddingProperty, new Thickness(0)),
                new Setter(HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch)
            }
        });

        var actions = new WrapPanel { Name = "PluginScanActions", Orientation = Orientation.Horizontal };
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
        _cancel.Click += (_, _) => { _operation?.Cancel(); _status.Text = "Cancelling…"; };
        _parallel.IsCheckedChanged += (_, _) =>
        {
            if (_updating || _operation is not null) return;
            try { _registry.SetParallelEnabled(_parallel.IsChecked == true); }
            catch (Exception ex) { _status.Text = ex.Message; }
            RefreshSelection();
        };
        _mode.SelectionChanged += (_, _) =>
        {
            if (_updating || _mode.SelectedItem is not PluginParallelMode mode) return;
            Change(entry => _registry.SetParallelMode(entry, mode));
        };
        _test.Click += async (_, _) =>
        {
            if (_list.SelectedItem is not PluginRegistration entry) return;
            await RunHelperAsync(true, async (executable, prefix, token) =>
            {
                _status.Text = $"Testing {entry.Description.Name} in a separate process…";
                var passed = await _registry.TestParallelAsync(entry, executable, prefix, token);
                _status.Text = passed ? "Test passed. Serial and parallel samples matched." :
                    "Test failed, timed out, or produced different samples. Automatic will use serial processing.";
            });
        };
        var scheduling = new WrapPanel
        {
            Children =
            {
                _parallel,
                new TextBlock { Text = "Selected plugin:", Margin = new Thickness(16, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center },
                _mode, _test
            }
        };
        var close = new Button { Content = "Close" };
        close.Click += (_, _) => Close();
        var bottom = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _toggle, _remove, _cancel, close } };
        var note = new TextBlock
        {
            Name = "PluginManagerNote",
            Text = "Plugins stay in their installed locations. Only compatible mono/stereo effects are enabled.",
            TextWrapping = TextWrapping.Wrap
        };

        var footer = new StackPanel { Name = "PluginManagerFooter", Spacing = 6,
            Children = { _details, scheduling, _hint, _status, note, bottom } };
        var listBox = new Border { Name = "PluginListBox", Child = _list, BorderThickness = new Thickness(1) };

        listBox[!Border.BorderBrushProperty] = new DynamicResourceExtension("EditorBorder");
        var grid = new Grid { Margin = new Thickness(18), RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        grid.Children.Add(actions);
        Grid.SetRow(listBox, 1); grid.Children.Add(listBox);
        Grid.SetRow(footer, 2); grid.Children.Add(footer);
        Content = grid;
        _list.SelectionChanged += (_, _) => RefreshSelection();
        Closing += (_, e) =>
        {
            if (_operation is null) return;
            e.Cancel = true;
            _operation.Cancel();
            _status.Text = "Cancelling; close once the current operation finishes.";
        };
        Refresh();
        _status.Text = registry.LoadError ?? "Add plugin files, scan a folder, or scan standard installation folders. Remove only unregisters a plugin.";
    }

    private static string ListStatus(PluginRegistration entry) =>
        entry.Description.Status == PluginStatus.Failed ? "Scan failed" : !entry.Supported ? "Unsupported" :
        !entry.Enabled ? "Disabled" : !entry.Available ? "Missing file" : "Enabled";

    /// <summary>Apply a catalog change to the selected registration if no scan is active.</summary>
    private void Change(Action<PluginRegistration> action)
    {
        if (_operation is not null || _list.SelectedItem is not PluginRegistration entry) return;
        try { action(entry); Refresh(); }
        catch (Exception ex) { _status.Text = ex.Message; RefreshSelection(); }
    }

    /// <summary>Reload sorted registrations while retaining the selected plugin key.</summary>
    private void Refresh()
    {
        var key = (_list.SelectedItem as PluginRegistration)?.Key;
        var entries = _registry.Entries.OrderBy(e => e.Description.Name).ToArray();
        _list.ItemsSource = entries;
        _list.SelectedItem = entries.FirstOrDefault(e => e.Key == key);
        RefreshSelection();
    }

    /// <summary>Update available actions and diagnostics for the selected plugin.</summary>
    private void RefreshSelection()
    {
        var entry = _list.SelectedItem as PluginRegistration;
        _toggle.IsEnabled = _operation is null && entry?.Supported == true;
        _toggle.Content = entry?.Enabled == true ? "Disable" : "Enable";
        _remove.IsEnabled = _operation is null && entry is not null;
        _updating = true;
        try
        {
            _parallel.IsChecked = PluginRegistry.ParallelSupported && _registry.ParallelEnabled;
            _parallel.IsEnabled = PluginRegistry.ParallelSupported && _operation is null;
            _mode.SelectedItem = entry?.ParallelMode;
            _mode.IsEnabled = _parallel.IsEnabled && _parallel.IsChecked == true && entry?.Supported == true;
            _test.IsEnabled = _mode.IsEnabled && entry is { Available: true, ParallelMode: PluginParallelMode.Automatic };
        }
        finally { _updating = false; }
        _hint.Text = !PluginRegistry.ParallelSupported ? "This system requires serial VST processing." :
            !_registry.ParallelEnabled ? "All VST effects will run serially. Your individual plugin choices are saved." :
            entry?.ParallelMode switch
            {
                PluginParallelMode.Enabled => "Enabled bypasses compatibility testing. An incompatible plugin can crash AudioNest.",
                PluginParallelMode.Disabled => "Chains using this plugin always run serially.",
                PluginParallelMode.Automatic when entry.Verified => "Test passed. Independent instances may run in parallel. Disable if you hear problems.",
                _ => "Automatic runs plugins serially until they pass a compatibility test. Enabled bypasses the test and can cause crashes."
            };
        // Keep the reserved location area stable for ordinary selections. Row
        // status already covers enable/availability; retain only useful diagnostics.
        _details.Text = entry is null ? "" : entry.Description.Path +
            (entry.Description.Status == PluginStatus.Failed || !entry.Supported ? $"\n{entry.Status}" : "");
    }

    /// <summary>Run isolated module scans off the UI thread and merge completed results.</summary>
    private async Task ScanAsync(IEnumerable<string> paths)
    {
        // Materialize selection before awaiting, and merge results only after a completed scan.
        var selected = paths.ToArray();
        if (selected.Length == 0) return;
        await RunHelperAsync(false, async (executable, prefix, token) =>
        {
            var scanner = PluginRegistry.CreateScanner(executable, prefix);
            var progress = new Progress<string>(path => _status.Text = $"Scanning {path}");
            var found = await Task.Run(() => PluginRegistry.Scan(selected, scanner, progress, token));
            token.ThrowIfCancellationRequested();
            _registry.Merge(found);
            var failed = found.Count(p => p.Status != PluginStatus.Ok);
            _status.Text = $"Scan results: {found.Count} entries, {failed} failed/unavailable; {_registry.EnabledEffects.Count()} enabled effects. Select a row for details.";
        });
    }

    private async Task RunHelperAsync(bool testing, Func<string, string[], CancellationToken, Task> work)
    {
        if (_operation is not null) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        foreach (var button in _scanButtons) button.IsEnabled = false;
        _cancel.Content = testing ? "Cancel test" : "Cancel scan";
        _cancel.IsVisible = true;

        RefreshSelection();
        try
        {
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the plugin scanner.");
            var prefix = Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                ? new[] { Path.Combine(AppContext.BaseDirectory, "AudioNest.Desktop.dll") } : [];
            await work(executable, prefix, cancellation.Token);
        }
        catch (OperationCanceledException) { _status.Text = testing ? "Test cancelled." : "Scan cancelled. Previous registrations retained."; }
        catch (Exception ex) { _status.Text = (testing ? "Test failed: " : "Scan failed: ") + ex.Message; }
        finally
        {
            _operation = null;
            foreach (var button in _scanButtons) button.IsEnabled = true;
            _cancel.IsVisible = false;
            Refresh();
        }
    }
}
