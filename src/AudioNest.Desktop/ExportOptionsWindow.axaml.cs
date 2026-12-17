using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace AudioNest.Desktop;

public partial class ExportOptionsWindow : Window
{
    private readonly ExportOptionsViewModel _vm;
    private readonly Func<string, Task>? _checkDestination;
    private bool _checking;

    /// <summary>Bind export format and path validation to the dialog.</summary>
    public ExportOptionsWindow(bool hasAudio, string suggestedName = "Mixdown", Func<string, Task>? checkDestination = null)
    {
        InitializeComponent();
        _checkDestination = checkDestination;
        DataContext = _vm = new ExportOptionsViewModel(hasAudio, suggestedName);
    }

    /// <summary>Choose a destination using the selected encoder's extension.</summary>
    private async void BrowseClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var type = new FilePickerFileType(_vm.SelectedFormat.Name) { Patterns = ["*." + _vm.SelectedFormat.Extension] };
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                SuggestedFileName = System.IO.Path.GetFileName(_vm.Path),
                DefaultExtension = _vm.SelectedFormat.Extension,
                FileTypeChoices = [type],
                ShowOverwritePrompt = false
            });
            if (file?.TryGetLocalPath() is { } path) _vm.Path = path;
        }
        catch (Exception ex) { _vm.Path = ""; ToolTip.SetTip(this, ex.Message); }
    }

    private void CancelClick(object? sender, RoutedEventArgs e) => Close(null);

    /// <summary>Confirm overwrite and return the validated export request.</summary>
    private async void ExportClick(object? sender, RoutedEventArgs e)
    {
        if (_checking || !_vm.CanExport) return;
        var path = _vm.Path;
        var format = _vm.SelectedFormat.Format;

        // Do not invite the user to confirm an overwrite that would destroy
        // project media. A slow path check must not approve a newer selection.
        if (_checkDestination is not null && File.Exists(path))
        {
            _checking = true;
            try { await _checkDestination(path); }
            catch (Exception error)
            {
                if (IsVisible && path == _vm.Path && format == _vm.SelectedFormat.Format)
                    _vm.RejectDestination(error.Message);
                return;
            }
            finally { _checking = false; }

            if (!IsVisible || path != _vm.Path || format != _vm.SelectedFormat.Format) return;
        }

        if (File.Exists(path))
        {
            var confirm = new Window { Title = "Replace existing file?", Width = 390, Height = 160, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var yes = new Button { Content = "Replace" };
            var no = new Button { Content = "Cancel" };
            yes.Click += (_, _) => confirm.Close(true);
            no.Click += (_, _) => confirm.Close(false);
            confirm.Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(18),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "An output file already exists. Replace it?" },
                    new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { no, yes } }
                }
            };
            if (!await confirm.ShowDialog<bool>(this)) return;
        }

        Close(new ExportRequest(System.IO.Path.GetFullPath(path), format));
    }
}
