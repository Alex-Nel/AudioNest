using AudioNest.Domain;
using Avalonia.Controls;

namespace AudioNest.Desktop;

public partial class MainWindow
{
    private MenuItem? _packageMenu;
    private NativeMenu? _nativePackageMenu;
    private int _packageMenuRevision = -1;
    private readonly List<UiCommand> _packageMenuCommands = [];

    private void RefreshPackageMenu()
    {
        if (_packageMenu is null || _nativePackageMenu is null) return;
        if (_packageMenuRevision != _vm.Packages.Revision)
        {
            _packageMenuRevision = _vm.Packages.Revision;
            _packageMenu.Items.Clear();
            _nativePackageMenu.Items.Clear();
            _packageMenuCommands.Clear();
            foreach (var package in _vm.Packages.Packages.OrderBy(p => p.Name))
            {
                var command = new UiCommand(() => _vm.AddPackage(package), () => _vm.HasEffectTarget && _vm.Packages.Find(package.Id) is not null);
                _packageMenuCommands.Add(command);
                _packageMenu.Items.Add(new MenuItem { Header = package.Name, Command = command });
                _nativePackageMenu.Items.Add(new NativeMenuItem { Header = package.Name, Command = command });
            }
            if (_packageMenu.Items.Count == 0)
            {
                _packageMenu.Items.Add(new MenuItem { Header = "No saved packages", IsEnabled = false });
                _nativePackageMenu.Items.Add(new NativeMenuItem { Header = "No saved packages", IsEnabled = false });
            }
        }
        foreach (var command in _packageMenuCommands) command.Refresh();
    }
    private async Task SaveCurrentPackageAsync()
    {
        if (!_vm.HasEffectTarget || _vm.FocusedEffects.IsEmpty) return;
        var dialog = new SaveEffectPackageWindow(EffectPackages.Flatten(_vm.FocusedEffects));
        if (await dialog.ShowDialog<EffectPackageDefinition?>(this) is { } definition) _vm.Packages.Save(definition);
    }
    private void OnPackageActionRequested(PackageEffectEditorViewModel editor, PackageAction action) => RunMenuAsync(async () =>
    {
        if (!editor.CanEdit) return;
        var expected = editor.Description;
        bool Current() => editor.CanEdit && ReferenceEquals(editor.Description, expected);
        switch (action)
        {
            case PackageAction.Reset:
                if (await PackageDialogs.ConfirmAsync(this, "Reset package", "Replace this applied group's effects with the saved configuration? Other instances will not change.", "Reset") && Current())
                    editor.ResetToSaved();
                break;
            case PackageAction.SaveAsNew:
                var dialog = new SaveEffectPackageWindow(editor.Package.Effects, editor.Name, editor.DescriptionText);
                if (await dialog.ShowDialog<EffectPackageDefinition?>(this) is { } definition) _vm.Packages.Save(definition);
                break;
            case PackageAction.UpdateSaved:
                var saved = _vm.Packages.Find(editor.Package.Saved.Id);
                if (saved is not null &&
                    await PackageDialogs.ConfirmAsync(this, "Update saved package", $"Replace “{saved.Name}” in the library with this group's configuration? Other applied copies will not change.", "Update") &&
                    Current() && ReferenceEquals(_vm.Packages.Find(saved.Id), saved))
                    _vm.Packages.Save(saved with { Effects = EffectPackages.Copy(editor.Package.Effects) });
                break;
            case PackageAction.Ungroup: editor.Ungroup(); break;
            case PackageAction.Remove: editor.Remove.Execute(null); break;
        }
    });
}
