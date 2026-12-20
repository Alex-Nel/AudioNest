using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AudioNest.Desktop;

// Dialogs gather user decisions; the view model owns the resulting edits and I/O.
public partial class MainWindow
{
    private bool _fileActionPending;

    // Pickers and discard prompts open before the view model starts a job.
    // Share one guard across shortcuts, toolbar, context and native menus.
    private void RunFileAction(Func<Task> action)
    {
        if (_fileActionPending || _confirmingClose || !_vm.CanEdit) return;
        _fileActionPending = true;
        RunMenuAsync(async () =>
        {
            try { await action(); }
            finally { _fileActionPending = false; }
        });
    }

    internal Task ShowRecoveredTakesAsync(IReadOnlyList<string> takes)
    {
        var dialog = new Window
        {
            Title = "Recovered recordings",
            Width = 540,
            Height = 270,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var close = new Button { Content = "Close", IsDefault = true, IsCancel = true };
        close.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = "Use Import to add these recovered recordings to a project:" },
                new TextBox { Text = string.Join(Environment.NewLine, takes), IsReadOnly = true,
                    AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Height = 120 },
                close
            }
        };
        return dialog.ShowDialog(this);
    }

    /// <summary>Prompt for a track name, then rename the captured track ID.</summary>
    private async Task RenameTrackAsync(Guid id)
    {
        var track = _vm.Project.Tracks.FirstOrDefault(t => t.Id == id);
        if (track is null) return;
        var dialog = new Window { Title = "Rename track", Width = 360, Height = 160, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var name = new TextBox { Name = "TrackNameBox", Text = track.Name, MaxLength = 120 };
        var accept = new Button { Name = "RenameTrackButton", Content = "Rename", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };

        accept.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(name.Text)) dialog.Close(name.Text.Trim());
        };

        cancel.Click += (_, _) => dialog.Close(null);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 12,
            Children = { name, new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, Children = { accept, cancel } } }
        };

        dialog.Opened += (_, _) =>
        {
            name.Focus();
            name.SelectAll();
        };

        var result = await dialog.ShowDialog<string?>(this);
        if (result is not null) _vm.RenameTrack(id, result);
    }

    /// <summary>Ask before losing a dirty project; clean projects need no dialog.</summary>
    private async Task<bool> ConfirmDiscardAsync()
    {
        if (!_vm.IsDirty) return true;

        var dialog = new Window { Title = "Unsaved changes", Width = 360, Height = 160, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var cancel = new Button { Name = "KeepEditingButton", Content = "Keep editing" };
        var discard = new Button { Name = "DiscardChangesButton", Content = "Discard changes" };

        cancel.Click += (_, _) => dialog.Close(false);
        discard.Click += (_, _) => dialog.Close(true);

        dialog.Content = new StackPanel
        {
            Name = "DiscardDialogContent",
            Margin = new Avalonia.Thickness(24),
            Spacing = 18,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Name = "DiscardDialogMessage",
                    Text = "Discard unsaved project changes?",
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    TextAlignment = Avalonia.Media.TextAlignment.Center,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap
                },
                new StackPanel
                {
                    Name = "DiscardDialogActions",
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    Spacing = 12,
                    Children = { cancel, discard }
                }
            }
        };

        return await dialog.ShowDialog<bool>(this);
    }

    /// <summary>Defer close until recording and unsaved-change decisions complete.</summary>
    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_confirmingClose || _fileActionPending) return;
        _confirmingClose = true;

        // Never re-enter Close inside the original Closing callback, even when the
        // confirmation task completes synchronously (e.g. a clean new project).
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (_vm.IsBusy) return;
                if (_vm.IsRecording) await _vm.StopAsync();
                if (await ConfirmDiscardAsync())
                {
                    await _vm.CancelPreviewsAsync();
                    if (_vm.IsBusy || _vm.IsRecording) return;
                    _allowClose = true;
                    Close();
                }
            }
            finally { _confirmingClose = false; }
        });
    }

    /// <summary>Return the local path chosen by the single-file open picker.</summary>
    private async Task<string?> PickOpenAsync(FilePickerFileType type)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { AllowMultiple = false, FileTypeFilter = [type] });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    /// <summary>Return a save path after the platform's overwrite prompt.</summary>
    private async Task<string?> PickSaveAsync(FilePickerFileType type, string name, string extension)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        { SuggestedFileName = name, DefaultExtension = extension, FileTypeChoices = [type], ShowOverwritePrompt = true });
        return file?.TryGetLocalPath();
    }

    /// <summary>Reuse the project path unless Save As requests a new destination.</summary>
    private async Task SaveAsync(bool saveAs)
    {
        var path = !saveAs ? _vm.ProjectPath : null;
        path ??= await PickSaveAsync(ProjectType, "Untitled.audionest", "audionest");
        if (path is not null) await _vm.SaveAsync(path);
    }

    /// <summary>Create a new project only after the discard decision.</summary>
    private async Task NewProjectAsync()
    {
        if (_vm.CanEdit && await ConfirmDiscardAsync()) _vm.New();
    }

    /// <summary>Confirm unsaved changes, pick a project, and load it.</summary>
    private async Task OpenProjectAsync()
    {
        if (!await ConfirmDiscardAsync()) return;
        var path = await PickOpenAsync(ProjectType);
        if (path is not null) await _vm.OpenAsync(path);
    }

    /// <summary>Import selected files end-to-end in picker order.</summary>
    private async Task ImportAudioAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { AllowMultiple = true, FileTypeFilter = [AudioType] });
        var paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToArray();
        if (paths.Length != files.Count)
        {
            _vm.ReportError(new IOException("Import requires local files. Download the selected audio and try again."));
            return;
        }
        await _vm.ImportFilesAsync(paths);
    }

    /// <summary>Collect format and path before starting the offline export.</summary>
    private async Task ExportAudioAsync()
    {
        var dialog = new ExportOptionsWindow(_vm.Project.Duration > 0, checkDestination: _vm.CheckExportAsync);
        var request = await dialog.ShowDialog<ExportRequest?>(this);
        if (request is not null) await _vm.ExportAsync(request.Path, request.Format);
    }

    private void OnClipExportRequested(Guid clipId) => RunFileAction(async () =>
    {
        if (!_vm.CanExportClip(clipId)) return;
        var clip = _vm.Project.Tracks.SelectMany(t => t.Clips).First(c => c.Id == clipId);
        var dialog = new ExportOptionsWindow(true, clip.Name, _vm.CheckExportAsync) { Title = "Export clip" };
        var request = await dialog.ShowDialog<ExportRequest?>(this);
        if (request is not null) await _vm.ExportClipAsync(clipId, request.Path, request.Format);
    });
}
