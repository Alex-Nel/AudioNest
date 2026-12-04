using System.Collections.Immutable;
using AudioNest.Domain;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace AudioNest.Desktop;

internal static class PackageDialogs
{
    public static async Task<bool> ConfirmAsync(Window owner, string title, string message, string action)
    {
        var dialog = new Window { Title = title, Width = 440, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var accept = new Button { Content = action };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        accept.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, accept } }
            }
        };
        return await dialog.ShowDialog<bool>(owner);
    }
    public static async Task OpenPluginAsync(Window owner, MainViewModel vm, PluginEffectEditorViewModel editor)
    {
        if (!editor.CanOpen || vm.Plugins.Find(editor.Plugin) is not { } registration) return;
        var expected = editor.Description;
        using var session = new AudioNest.Plugins.PluginSession(registration, editor.Plugin);
        using var dialog = new PluginEditorWindow(session, vm.Project.SampleRate);
        if (await dialog.ShowDialog<string?>(owner) is { } state) editor.ApplyState(expected, state);
    }
}

public sealed class SaveEffectPackageWindow : Window
{
    public SaveEffectPackageWindow(ImmutableArray<EffectSpec> effects, string name = "", string description = "")
    {
        Title = "Save Effect Package"; Width = 480; Height = 500; MinWidth = 360; MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var nameBox = new TextBox { Name = "PackageName", Text = name, MaxLength = 120 };
        var descriptionBox = new TextBox { Name = "PackageDescription", Text = description, MaxLength = 2000, AcceptsReturn = true, MinHeight = 60 };
        var choices = effects.Select(e => new CheckBox { Content = EffectPackages.Name(e), IsChecked = true, Tag = e }).ToArray();
        var error = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap };
        var save = new Button { Name = "SavePackage", Content = "Save package", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        save.Click += (_, _) =>
        {
            try
            {
                var selected = choices.Where(c => c.IsChecked == true).Select(c => (EffectSpec)c.Tag!).ToImmutableArray();
                if (selected.IsEmpty) throw new InvalidDataException("Select at least one effect.");
                var definition = new EffectPackageDefinition(Guid.NewGuid(), (nameBox.Text ?? "").Trim(), (descriptionBox.Text ?? "").Trim(), EffectPackages.Copy(selected));
                definition.Validate();
                Close(definition);
            }
            catch (Exception ex) { error.Text = ex.Message; }
        };
        cancel.Click += (_, _) => Close();
        var grid = new Grid { Margin = new Thickness(18), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,*,Auto,Auto"), RowSpacing = 8 };
        void Row(Control control, int row) { Grid.SetRow(control, row); grid.Children.Add(control); }
        Row(new TextBlock { Text = "Name" }, 0); Row(nameBox, 1);
        Row(new TextBlock { Text = "Description" }, 2); Row(descriptionBox, 3);
        Row(new TextBlock { Text = "Included effects, in processing order:" }, 4);
        var included = new StackPanel();
        foreach (var choice in choices) included.Children.Add(choice);
        Row(new ScrollViewer { Content = included }, 5);
        Row(error, 6);
        Row(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, save } }, 7);
        Content = grid;
    }
}

public sealed class EffectPackageEditorWindow : Window, IDisposable
{
    private readonly MainViewModel _draft;
    private readonly TextBlock _error = new() { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap };
    public EffectPackageEditorWindow(MainViewModel main, EffectPackageDefinition definition)
    {
        _draft = main.CreatePackageDraft(definition.Effects);
        Title = "Edit Effect Package"; Width = 560; Height = 720; MinWidth = 400; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var name = new TextBox { Name = "PackageName", Text = definition.Name, MaxLength = 120 };
        var description = new TextBox { Name = "PackageDescription", Text = definition.Description, MaxLength = 2000, AcceptsReturn = true, MinHeight = 50 };
        var builtins = new ComboBox { Name = "PackageEffectChoice", ItemsSource = BuiltInEffects.Available.Select(BuiltInEffects.Name).ToArray(), SelectedIndex = 0 };
        var add = new Button { Content = "Add effect" };
        add.Click += (_, _) => { if (builtins.SelectedIndex >= 0) _draft.AddEffect(BuiltInEffects.Available[builtins.SelectedIndex]); };
        var plugins = new ComboBox { ItemsSource = main.Plugins.EnabledEffects.ToArray(), PlaceholderText = "Registered plugins" };
        var addPlugin = new Button { Content = "Add plugin" };
        addPlugin.Click += (_, _) => { if (plugins.SelectedItem is AudioNest.Plugins.PluginRegistration plugin) _draft.AddPlugin(plugin); };
        var undo = new Button { Content = "Undo" }; undo.Click += (_, _) => _draft.Undo();
        var redo = new Button { Content = "Redo" }; redo.Click += (_, _) => _draft.Redo();
        var save = new Button { Name = "SavePackageEdits", Content = "Save package" };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        save.Click += (_, _) =>
        {
            try
            {
                foreach (var editor in _draft.Inspector.AllEditors) editor.EndAdjustment();
                var result = definition with { Name = (name.Text ?? "").Trim(), Description = (description.Text ?? "").Trim(), Effects = EffectPackages.Copy(_draft.FocusedEffects) };
                result.Validate();
                Close(result);
            }
            catch (Exception ex) { _error.Text = ex.Message; }
        };
        cancel.Click += (_, _) => Close();
        var grid = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto,Auto"), RowSpacing = 8 };
        void Row(Control control, int row) { Grid.SetRow(control, row); grid.Children.Add(control); }
        Row(new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "Name" }, name } }, 0);
        Row(new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "Description" }, description } }, 1);
        Row(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { builtins, add, undo, redo } }, 2);
        Row(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { plugins, addPlugin } }, 3);
        Row(new ClipInspectorView { DataContext = _draft.Inspector }, 4);
        Row(_error, 5);
        Row(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, save } }, 6);
        Content = grid;
        _draft.PluginEditorRequested += OnPluginEditor;
        _draft.PropertyChanged += OnDraftChanged;
        Closed += (_, _) => Dispose();
    }
    private void OnDraftChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        _error.Text = _draft.Status.StartsWith("Error:", StringComparison.Ordinal) ? _draft.Status : "";
    private async void OnPluginEditor(PluginEffectEditorViewModel editor)
    {
        try { await PackageDialogs.OpenPluginAsync(this, _draft, editor); }
        catch (Exception ex) { _error.Text = ex.Message; }
    }
    private bool _disposed;
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _draft.PluginEditorRequested -= OnPluginEditor;
        _draft.PropertyChanged -= OnDraftChanged;
        _draft.Dispose();
    }
}
