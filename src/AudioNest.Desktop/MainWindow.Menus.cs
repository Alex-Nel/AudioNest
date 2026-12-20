using Avalonia.Controls;
using Avalonia.Input;

namespace AudioNest.Desktop;

public partial class MainWindow
{
    private readonly List<UiCommand> _menuCommands = [];
    private readonly List<(MenuItem Item, NativeMenuItem Native, Func<bool> Checked)> _menuChecks = [];
    private readonly List<UiCommand> _pluginMenuCommands = [];
    private MenuItem? _pluginMenu;
    private NativeMenu? _nativePluginMenu;
    private string? _pluginMenuStamp;
    private AudioDiagnosticsWindow? _diagnostics;

    private void ShowDiagnostics()
    {
        if (_diagnostics is null)
        {
            _diagnostics = new AudioDiagnosticsWindow(_vm.Diagnostics);
            _diagnostics.Closed += (_, _) => _diagnostics = null;
            _diagnostics.Show(this);
        }
        else _diagnostics.Activate();
    }

    // The same command objects and enabled/check state drive both menu implementations.
    private void BuildMenus()
    {
        var native = new NativeMenu();
        var modifier = OperatingSystem.IsMacOS() ? "Meta" : "Ctrl";
        bool Editable() => _vm.CanEdit;
        bool Clip() => _vm.HasSelectedClip;
        bool Track() => _vm.HasSelectedTrack;

        // Populate Avalonia and native menu trees together using shared commands.
        (MenuItem Item, NativeMenu Native) Section(string header)
        {
            var item = new MenuItem { Header = header };
            item.Classes.Add("topLevel");
            var submenu = new NativeMenu();
            EditorMenuBar.Items.Add(item);
            native.Items.Add(new NativeMenuItem { Header = header, Menu = submenu });
            return (item, submenu);
        }

        void Item((MenuItem Item, NativeMenu Native) section, string header, Action action, Func<bool>? enabled = null, string? shortcut = null, Func<bool>? check = null)
        {
            var command = new UiCommand(action, enabled);
            _menuCommands.Add(command);
            var gesture = shortcut is null ? null : KeyGesture.Parse(shortcut);
            var item = new MenuItem { Header = header, Command = command, InputGesture = gesture };
            var nativeItem = new NativeMenuItem { Header = header, Command = command, Gesture = gesture };

            if (check is not null)
            {
                item.ToggleType = MenuItemToggleType.CheckBox;
                nativeItem.ToggleType = MenuItemToggleType.CheckBox;
                _menuChecks.Add((item, nativeItem, check));
            }

            section.Item.Items.Add(item);
            section.Native.Items.Add(nativeItem);
        }

        void AsyncItem((MenuItem Item, NativeMenu Native) section, string header, Func<Task> action,
            Func<bool>? enabled = null, string? shortcut = null) =>
            Item(section, header, () => RunMenuAsync(action), enabled, shortcut);

        void Separate((MenuItem Item, NativeMenu Native) section)
        {
            section.Item.Items.Add(new Separator());
            section.Native.Items.Add(new NativeMenuItemSeparator());
        }

        var file = Section("File");
        void FileItem(string header, Func<Task> action, string? shortcut = null) =>
            Item(file, header, () => RunFileAction(action), Editable, shortcut);

        FileItem("New project", NewProjectAsync, $"{modifier}+N");
        FileItem("Open project…", OpenProjectAsync, $"{modifier}+O");
        Separate(file);
        FileItem("Save", () => SaveAsync(false), $"{modifier}+S");
        FileItem("Save as…", () => SaveAsync(true), $"{modifier}+Shift+S");
        Separate(file);
        FileItem("Import audio…", ImportAudioAsync, $"{modifier}+I");
        FileItem("Export…", ExportAudioAsync);
        Separate(file);
        Item(file, "Close window", Close, () => !_vm.IsBusy);

        var edit = Section("Edit");
        Item(edit, "Undo", _vm.Undo, () => _vm.CanUndo, $"{modifier}+Z");
        Item(edit, "Redo", _vm.Redo, () => _vm.CanRedo, $"{modifier}+Shift+Z");
        Separate(edit);
        Item(edit, "Cut", _vm.Cut, Clip, $"{modifier}+X");
        Item(edit, "Copy", _vm.Copy, Clip, $"{modifier}+C");
        Item(edit, "Paste", _vm.Paste, () => _vm.CanPaste, $"{modifier}+V");
        Separate(edit);
        Item(edit, "Split clip at playhead", _vm.Split, Clip);
        Item(edit, "Delete clip", _vm.Delete, Clip);
        Separate(edit);
        Item(edit, "Add stereo track", _vm.AddTrack, Editable);
        Item(edit, "Add mono track", _vm.AddMonoTrack, Editable);
        Item(edit, "Delete selected track", _vm.DeleteSelectedTrack, Track);
        Separate(edit);
        AsyncItem(edit, "Project sample rate…", ChangeSampleRateAsync, Editable);
        Separate(edit);
        AsyncItem(edit, "Input/Output Devices…", () => new AudioDevicesWindow(_vm.CreateAudioDeviceOptions()).ShowDialog(this), Editable);
        if (_vm.Cache is { } cache)
            AsyncItem(edit, "Audio Cache…", () => new AudioCacheWindow(cache).ShowDialog(this), Editable);

        var view = Section("View");
        Item(view, "Zoom in", () => ZoomAroundPlayhead(1.4));
        Item(view, "Zoom out", () => ZoomAroundPlayhead(1 / 1.4));
        Item(view, "Fit project", () => { _vm.FitProject(); TimelineScroll.Offset = default; });
        Separate(view);
        Item(view, "Dark mode", () => _vm.IsDarkMode = !_vm.IsDarkMode, check: () => _vm.IsDarkMode);
        Separate(view);
        Item(view, "Audio Diagnostics…", ShowDiagnostics);

        var effects = Section("Effects");
        _pluginMenu = new MenuItem { Header = "Plugins" };
        _nativePluginMenu = new NativeMenu();
        effects.Item.Items.Add(_pluginMenu);
        effects.Native.Items.Add(new NativeMenuItem { Header = "Plugins", Menu = _nativePluginMenu });
        Separate(effects);
        foreach (var kind in Domain.BuiltInEffects.Available)
            Item(effects, $"Add {Domain.BuiltInEffects.Name(kind)}", () => _vm.AddEffect(kind), () => _vm.HasEffectTarget);
        Separate(effects);
        _packageMenu = new MenuItem { Header = "Add Effect Package" };
        _nativePackageMenu = new NativeMenu();
        effects.Item.Items.Add(_packageMenu);
        effects.Native.Items.Add(new NativeMenuItem { Header = "Add Effect Package", Menu = _nativePackageMenu });
        AsyncItem(effects, "Save current effects as package…", SaveCurrentPackageAsync,
            () => _vm.HasEffectTarget && !_vm.FocusedEffects.IsEmpty);
        AsyncItem(effects, "Manage effect packages…", () => new EffectPackageManagerWindow(_vm).ShowDialog(this), Editable);

        var tools = Section("Tools");
        AsyncItem(tools, "Plugin Manager", () => new PluginManagerWindow(_vm.Plugins).ShowDialog(this), Editable);
        Item(tools, "Refresh plugins", _vm.RefreshPlugins, Editable);
        AsyncItem(tools, "Reprocess timeline audio", _vm.ReprocessTimelineAsync,
            () => Editable() && _vm.Project.Duration > 0);
        Separate(tools);
        Item(tools, "Selection tool", () => _vm.SetTool(TimelineTool.Selection), Editable, "V", () => _vm.IsSelectionTool);
        Item(tools, "Track select forward tool", () => _vm.SetTool(TimelineTool.TrackSelectForward), Editable, "A", () => _vm.IsTrackSelectForwardTool);
        Item(tools, "Razor tool", () => _vm.SetTool(TimelineTool.Razor), Editable, "C", () => _vm.IsRazorTool);
        Item(tools, "Hand tool", () => _vm.SetTool(TimelineTool.Hand), Editable, "H", () => _vm.IsHandTool);
        Separate(tools);
        Item(tools, "Snap clips", () => _vm.IsSnappingEnabled = !_vm.IsSnappingEnabled, check: () => _vm.IsSnappingEnabled);
        Item(tools, "Loop", () => _vm.StopAtProjectEnd = !_vm.StopAtProjectEnd, check: () => _vm.StopAtProjectEnd);

        var help = Section("Help");
        AsyncItem(help, "Keyboard shortcuts", () => new KeyboardShortcutsWindow().ShowDialog(this));
        Separate(help);
        AsyncItem(help, "About AudioNest", () => new AboutWindow().ShowDialog(this));

        if (OperatingSystem.IsMacOS()) NativeMenu.SetMenu(this, native);
        RefreshMenus();
    }

    /// <summary>Hide the in-window menu only after the native menu has exported.</summary>
    private void UpdateMenuExport() => EditorMenuBar.IsVisible =
        !OperatingSystem.IsMacOS() || !NativeMenu.GetIsNativeMenuExported(this);

    /// <summary>Refresh command availability and check marks for both menu implementations.</summary>
    private void RefreshMenus()
    {
        RefreshPluginMenu();
        RefreshPackageMenu();
        foreach (var command in _menuCommands) command.Refresh();
        foreach (var command in _pluginMenuCommands) command.Refresh();
        foreach (var (item, native, check) in _menuChecks) item.IsChecked = native.IsChecked = check();
    }
    /// <summary>Rebuild plugin choices only when the enabled registry changes.</summary>
    private void RefreshPluginMenu()
    {
        if (_pluginMenu is null || _nativePluginMenu is null) return;
        var plugins = _vm.Plugins.EnabledEffects.ToArray();
        var stamp = $"{_vm.Plugins.Revision}:" + string.Join("|", plugins.Select(p => p.Key));
        if (_pluginMenuStamp == stamp) return;

        _pluginMenuStamp = stamp;
        _pluginMenu.Items.Clear();
        _nativePluginMenu.Items.Clear();
        _pluginMenuCommands.Clear();

        foreach (var plugin in plugins)
        {
            var command = new UiCommand(() => _vm.AddPlugin(plugin), () => _vm.HasEffectTarget && plugin.Available);
            _pluginMenuCommands.Add(command);
            var name = $"{plugin.Description.Name} ({plugin.Description.Format})";
            _pluginMenu.Items.Add(new MenuItem { Header = name, Command = command });
            _nativePluginMenu.Items.Add(new NativeMenuItem { Header = name, Command = command });
        }

        if (plugins.Length == 0)
        {
            _pluginMenu.Items.Add(new MenuItem { Header = "No enabled plugins", IsEnabled = false });
            _nativePluginMenu.Items.Add(new NativeMenuItem { Header = "No enabled plugins", IsEnabled = false });
        }
    }

    /// <summary>Report asynchronous menu errors through the main status area.</summary>
    private async void RunMenuAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { _vm.ReportError(ex); }
    }

    /// <summary>Prompt for a new clock rate and delegate conversion to the view model.</summary>
    private async Task ChangeSampleRateAsync()
    {
        if (!_vm.CanEdit) return;
        var dialog = new SampleRateWindow(_vm.Project.SampleRate);
        if (await dialog.ShowDialog<int?>(this) is { } rate) await _vm.ChangeSampleRateAsync(rate);
    }
}
