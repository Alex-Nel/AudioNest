using AudioNest.Domain;
using AudioNest.Persistence;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;

namespace AudioNest.Desktop;

/// <summary>Library-only actions and layout; pointer reordering is in the Drag companion file.</summary>
public sealed partial class EffectPackageManagerWindow : Window
{
    private readonly MainViewModel _main;
    private readonly ListBox _list = new() { Name = "PackageList" };
    private readonly TextBox _search = new() { Name = "PackageSearch", PlaceholderText = "Search packages…" };
    private readonly TextBlock _description = new() { Name = "PackageDetailDescription", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _effects = new() { Name = "PackageDetailEffects", TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _status = new() { Name = "PackageStatus", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.IndianRed, IsVisible = false };
    private readonly Grid _listHost = new() { Name = "PackageListHost" };
    private readonly Border _indicator = new() { Name = "PackageDropIndicator", Height = 2, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, IsVisible = false };
    private readonly List<Button> _selectionActions = [];
    private readonly Button _undo;
    private readonly Button _redo;
    private EffectPackageDefinition[] _visible = [];
    private static readonly FilePickerFileType PackageType = new("Audio package") { Patterns = ["*" + EffectPackageLibrary.FileExtension] };
    private static readonly FilePickerFileType LegacyPackageType = new("Legacy effect package") { Patterns = ["*.audionest-effects", "*.json"] };

    /// <summary>Compose library actions, searchable list, details, and independent history.</summary>
    public EffectPackageManagerWindow(MainViewModel main)
    {
        _main = main;
        _status.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty) _status.IsVisible = !string.IsNullOrEmpty(_status.Text);
        };
        
        Title = "Effect Packages";
        Width = 900;
        Height = 600;
        MinWidth = 700;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        this[!BackgroundProperty] = new DynamicResourceExtension("DialogBackground");
        this[!ForegroundProperty] = new DynamicResourceExtension("EditorText");

        _list.ItemTemplate = new FuncDataTemplate<EffectPackageDefinition>((package, _) =>
        {
            var row = LineBox(new TextBlock { Text = package?.Name, TextWrapping = TextWrapping.Wrap }, new Thickness(0, 0, 0, 1));
            row.Classes.Add("packageListRow");
            row.Padding = new Thickness(12, 10);
            ToolTip.SetTip(row, "Drag to reorder packages");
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

        _list.Styles.Add(new Style(x => x.OfType<ListBoxItem>().Class("dragging"))
        {
            Setters = { new Setter(OpacityProperty, 0.45) }
        });

        var creation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        creation.Children.Add(Action("New…", () => EditAsync(null)));
        creation.Children.Add(Action("Import…", async () =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Import audio packages", FileTypeFilter = [PackageType, LegacyPackageType] });
            if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) _main.Packages.Import(path);
        }));

        _undo = Action("Undo library change", () => { _main.Packages.Undo(); return Task.CompletedTask; });
        _redo = Action("Redo library change", () => { _main.Packages.Redo(); return Task.CompletedTask; });

        var history = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { _undo, _redo } };
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        top.Children.Add(creation); Grid.SetColumn(history, 1); top.Children.Add(history);

        var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 4), VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(Action("Edit…", () => EditAsync(_list.SelectedItem as EffectPackageDefinition, true), true));
        actions.Children.Add(Action("Export…", ExportAsync, true));
        actions.Children.Add(Action("Duplicate", () =>
        {
            if (_list.SelectedItem is EffectPackageDefinition selected) _main.Packages.Duplicate(selected.Id);
            return Task.CompletedTask;
        }, true));

        actions.Children.Add(Action("Delete", async () =>
        {
            if (_list.SelectedItem is EffectPackageDefinition selected &&
                await PackageDialogs.ConfirmAsync(this, "Delete package", $"Delete “{selected.Name}” from the library? Applied copies in projects will remain intact.", "Delete"))
                _main.Packages.Delete(selected.Id);
        }, true));

        foreach (var button in actions.Children.OfType<Button>()) button.Margin = new Thickness(0, 0, 6, 0);

        _search.Margin = new Thickness(8);
        var details = new StackPanel
        {
            Children =
            {
                DetailSection("Description:", _description, true), DetailSection("Effects:", _effects, false)
            }
        };

        _listHost.Children.Add(_list);
        _indicator[!BackgroundProperty] = new DynamicResourceExtension("EditorAccent");
        _listHost.Children.Add(_indicator);
        var panes = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,3*"), RowDefinitions = new RowDefinitions("Auto,*") };

        Add(panes, LineBox(_search, new Thickness(0, 0, 1, 1)), 0, 0);
        Add(panes, LineBox(actions, new Thickness(0, 0, 0, 1)), 0, 1);
        Add(panes, LineBox(_listHost, new Thickness(0, 0, 1, 0)), 1, 0);
        Add(panes, new ScrollViewer { Content = details, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }, 1, 1);

        var box = LineBox(panes, new Thickness(1)); box.Name = "PackagePanesBox";
        var note = new TextBlock
        {
            Name = "PackageNote",
            Text = "Note: Library changes do not update applied copies in projects.",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };

        var close = Action("Close", () => { Close(); return Task.CompletedTask; });
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.VerticalAlignment = VerticalAlignment.Center;

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16 };
        Add(footer, note, 0); Add(footer, close, 0, 1);

        var bottom = new StackPanel { Spacing = 12, Children = { _status, footer } };
        var grid = new Grid { Margin = new Thickness(18), RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 12 };
        Add(grid, top, 0); Add(grid, box, 1); Add(grid, bottom, 2);

        Content = grid;
        _search.TextChanged += (_, _) => Refresh();
        _list.SelectionChanged += (_, _) => ShowDetails();
        _status.Text = main.Packages.LoadError;
        InitializeDragging();

        Opened += (_, _) => { _main.Packages.Changed += OnLibraryChanged; Refresh(); };
        Closed += (_, _) => { _main.Packages.Changed -= OnLibraryChanged; CancelDrag(); };
        Refresh();
    }

    /// <summary>Place a child into a grid cell.</summary>
    private static void Add(Grid grid, Control control, int row, int column = 0)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        grid.Children.Add(control);
    }

    /// <summary>Wrap a pane in a themed separator border.</summary>
    private static Border LineBox(Control child, Thickness thickness)
    {
        var border = new Border { Child = child, BorderThickness = thickness };
        border[!BorderBrushProperty] = new DynamicResourceExtension("EditorBorder");
        return border;
    }

    /// <summary>Build one labelled, optionally separated detail area.</summary>
    private static Border DetailSection(string heading, Control child, bool separator)
    {
        var content = new StackPanel
        {
            Spacing = 6,
            Children = { new TextBlock { Text = heading, FontWeight = FontWeight.Bold }, child }
        };
        var section = LineBox(content, new Thickness(0, 0, 0, separator ? 1 : 0));
        section.Padding = new Thickness(12);
        return section;
    }

    /// <summary>Run a library action with drag cancellation and inline error reporting.</summary>
    private Button Action(string text, Func<Task> action, bool needsSelection = false)
    {
        var button = new Button { Content = text };
        button.Click += async (_, _) =>
        {
            CancelDrag();
            try
            {
                _status.Text = "";
                await action();
                Refresh();
            }
            catch (Exception ex) { _status.Text = ex.Message; }
        };

        if (needsSelection) _selectionActions.Add(button);
        return button;
    }

    /// <summary>Export the selected definition without changing applied project copies.</summary>
    private async Task ExportAsync()
    {
        if (_list.SelectedItem is not EffectPackageDefinition selected) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export audio package",
            SuggestedFileName = "package" + EffectPackageLibrary.FileExtension,
            DefaultExtension = EffectPackageLibrary.FileExtension[1..],
            FileTypeChoices = [PackageType],
            ShowOverwritePrompt = true
        });
        if (file?.TryGetLocalPath() is { } path) _main.Packages.Export(selected.Id, path);
    }

    /// <summary>Edit a private draft, confirming before replacing a saved definition.</summary>
    private async Task EditAsync(EffectPackageDefinition? selected, bool requireSelection = false)
    {
        if (requireSelection && selected is null) return;
        var original = selected;
        selected ??= new EffectPackageDefinition(Guid.NewGuid(), "", "", []);
        using var dialog = new EffectPackageEditorWindow(_main, selected);
        if (await dialog.ShowDialog<EffectPackageDefinition?>(this) is not { } result) return;
        if (original is not null &&
            !await PackageDialogs.ConfirmAsync(this, "Update saved package", "Replace the saved library configuration? Existing applied instances will not change.", "Update")) return;
        _main.Packages.Save(result);
    }

    private void OnLibraryChanged() => Refresh();

    /// <summary>Filter display entries while retaining the library's persisted order.</summary>
    private void Refresh()
    {
        // Filter for display only. Persisted order belongs to the library, not the current search view.
        CancelDrag();
        var id = (_list.SelectedItem as EffectPackageDefinition)?.Id;
        var query = _search.Text?.Trim() ?? "";
        _visible = _main.Packages.Packages.Where(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            p.Description.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();

        _list.ItemsSource = _visible;
        _list.SelectedItem = _visible.FirstOrDefault(p => p.Id == id) ?? _visible.FirstOrDefault();
        _undo.IsEnabled = _main.Packages.CanUndo;
        _redo.IsEnabled = _main.Packages.CanRedo;
        ShowDetails();
    }
    
    /// <summary>Describe the selected package and enable selection-dependent actions.</summary>
    private void ShowDetails()
    {
        var package = _list.SelectedItem as EffectPackageDefinition;
        _description.Text = package?.Description ?? "No package selected.";
        _effects.Text = package is null ? "" : string.Join("\n", package.Effects.Select((e, i) =>
            $"{i + 1}. {EffectPackages.Name(e)}{(e.Bypassed ? " (bypassed)" : "")}"));
        foreach (var action in _selectionActions) action.IsEnabled = package is not null;
    }
}
