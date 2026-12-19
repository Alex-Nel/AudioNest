using System.Collections.Immutable;
using AudioNest.Domain;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace AudioNest.Desktop;

// Shared modal helpers; each caller still decides whether to publish returned draft data.
internal static class PackageDialogs
{
    /// <summary>Show a modal confirmation and return the user's decision.</summary>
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

    /// <summary>Edit private plugin state and apply it only to a current effect editor.</summary>
    public static async Task OpenPluginAsync(Window owner, MainViewModel vm, PluginEffectEditorViewModel editor)
    {
        if (!editor.CanOpen || vm.Plugins.Find(editor.Plugin) is not { } registration) return;
        var expected = editor.Description;
        string? state;
        using (var session = AudioNest.Plugins.PluginSession.OpenForEditing(registration, editor.Plugin))
        using (var dialog = new PluginEditorWindow(session, vm.Project.SampleRate))
            state = await dialog.ShowDialog<string?>(owner);
        // Applying can immediately start another native render.
        if (state is not null) editor.ApplyState(expected, state);
    }
}

/// <summary>Choose and copy an existing chain into a new library definition without editing its source.</summary>
public sealed class SaveEffectPackageWindow : Window
{
    /// <summary>Choose which effects to copy into a validated new library definition.</summary>
    public SaveEffectPackageWindow(ImmutableArray<EffectSpec> effects, string name = "", string description = "")
    {
        Title = "Save Effect Package";
        Width = 480;
        Height = 500;
        MinWidth = 360;
        MinHeight = 320;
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
                // Copy checked effects so the new package cannot mutate its source chain.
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

/// <summary>Independent draft/history; closing without Save never publishes library or project edits.</summary>
public sealed class EffectPackageEditorWindow : Window, IDisposable
{
    private readonly MainViewModel _draft;
    private readonly TextBlock _error = new() { Name = "PackageEditorError", Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Button _undo = new() { Name = "UndoPackageEdit", Content = "Undo" };
    private readonly Button _redo = new() { Name = "RedoPackageEdit", Content = "Redo" };
    private readonly MenuFlyout _pluginMenu = new();

    /// <summary>Build an isolated effect editor with its own undo/redo history.</summary>
    public EffectPackageEditorWindow(MainViewModel main, EffectPackageDefinition definition)
    {
        _draft = main.CreatePackageDraft(definition.Effects);
        Title = "Edit Effect Package";
        Width = 560;
        Height = 720;
        MinWidth = 400;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        this[!BackgroundProperty] = new DynamicResourceExtension("EditorPanel");
        this[!ForegroundProperty] = new DynamicResourceExtension("EditorText");

        _error.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty) _error.IsVisible = !string.IsNullOrEmpty(_error.Text);
        };

        var name = new TextBox { Name = "PackageName", Text = definition.Name, MaxLength = 120 };
        var description = new TextBox { Name = "PackageDescription", Text = definition.Description, MaxLength = 2000, AcceptsReturn = true, MinHeight = 50 };
        var effects = new MenuFlyout();

        foreach (var kind in BuiltInEffects.Available)
            effects.Items.Add(new MenuItem
            {
                Header = BuiltInEffects.Name(kind),
                Command = new UiCommand(() => _draft.AddEffect(kind), () => !_disposed && _draft.HasEffectTarget)
            });

        var add = new DropDownButton { Name = "AddPackageEffect", Content = "Add Effect", Flyout = effects };
        var addPlugin = new DropDownButton { Name = "AddPackagePlugin", Content = "Add Plugin", Flyout = _pluginMenu };
        _pluginMenu.Opening += (_, _) => RefreshPluginMenu();
        RefreshPluginMenu();

        _undo.Click += (_, _) => _draft.Undo();
        _redo.Click += (_, _) => _draft.Redo();

        var save = new Button { Name = "SavePackageEdits", Content = "Save package" };
        var cancel = new Button { Content = "Cancel", IsCancel = true };

        save.Click += (_, _) =>
        {
            try
            {
                // Finish live parameter gestures before copying the draft into a result.
                foreach (var editor in _draft.Inspector.AllEditors) editor.EndAdjustment();
                var result = definition with { Name = (name.Text ?? "").Trim(), Description = (description.Text ?? "").Trim(), Effects = EffectPackages.Copy(_draft.FocusedEffects) };
                result.Validate();
                Close(result);
            }
            catch (Exception ex) { _error.Text = ex.Message; }
        };

        cancel.Click += (_, _) => Close();
        var grid = new Grid { Margin = new Thickness(16), RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"), RowSpacing = 8 };
        void Row(Control control, int row) { Grid.SetRow(control, row); grid.Children.Add(control); }
        
        Row(new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "Name" }, name } }, 0);
        Row(new StackPanel { Spacing = 4, Children = { new TextBlock { Text = "Description" }, description } }, 1);
        Row(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { add, addPlugin } }, 2);
        
        var box = new Border
        {
            Name = "PackageEffectsBox",
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Child = new ClipInspectorView { DataContext = _draft.Inspector }
        };

        box[!Border.BorderBrushProperty] = new DynamicResourceExtension("EditorBorder");
        Row(box, 3);
        
        var footer = new Grid { Name = "PackageEditorFooter", ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        footer.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _undo, _redo } });
        var completion = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, save }, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(completion, 1); footer.Children.Add(completion);
        Row(new StackPanel { Spacing = 8, Children = { _error, footer } }, 4);
        
        Content = grid;
        _draft.PluginEditorRequested += OnPluginEditor;
        _draft.PropertyChanged += OnDraftChanged;
        RefreshDraftState();
        Closed += (_, _) => Dispose();
    }

    /// <summary>Recheck plugin availability when the draft's add menu opens.</summary>
    private void RefreshPluginMenu()
    {
        _pluginMenu.Items.Clear();
        foreach (var plugin in _draft.Plugins.EnabledEffects)
        {
            var specification = plugin.Specification;
            _pluginMenu.Items.Add(new MenuItem
            {
                Header = $"{plugin.Description.Name} · {plugin.Description.Format} · {plugin.Description.Vendor}",
                Command = new UiCommand(() =>
                {
                    if (_draft.Plugins.Find(specification) is { Available: true } current) _draft.AddPlugin(current);
                }, () => !_disposed && _draft.HasEffectTarget && _draft.Plugins.Find(specification)?.Available == true)
            });
        }
        if (_pluginMenu.Items.Count == 0) _pluginMenu.Items.Add(new MenuItem { Header = "No registered plugins available", IsEnabled = false });
    }

    private void OnDraftChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => RefreshDraftState();
    
    /// <summary>Reflect draft errors and undo/redo availability without publishing it.</summary>
    private void RefreshDraftState()
    {
        _error.Text = _draft.Status.StartsWith("Error:", StringComparison.Ordinal) ? _draft.Status : "";
        _undo.IsEnabled = _draft.CanUndo;
        _redo.IsEnabled = _draft.CanRedo;
    }
    
    private async void OnPluginEditor(PluginEffectEditorViewModel editor)
    {
        try { await PackageDialogs.OpenPluginAsync(this, _draft, editor); }
        catch (Exception ex) { _error.Text = ex.Message; }
    }

    private bool _disposed;
    
    /// <summary>Detach draft handlers and release its private audio transport.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pluginMenu.Hide();
        _draft.PluginEditorRequested -= OnPluginEditor;
        _draft.PropertyChanged -= OnDraftChanged;
        _draft.Dispose();
    }
}
