using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace AudioNest.Desktop;

// Tunnel handlers reserve transport shortcuts while leaving text fields and modal dialogs alone.
public partial class MainWindow
{
    private static bool LeftAlt(KeyEventArgs e) => e.PhysicalKey == PhysicalKey.None
        ? e.Key == Key.LeftAlt : e.PhysicalKey == PhysicalKey.AltLeft;
    private static bool LeftShift(KeyEventArgs e) => e.PhysicalKey == PhysicalKey.None
        ? e.Key == Key.LeftShift : e.PhysicalKey == PhysicalKey.ShiftLeft;

    /// <summary>Release modifier state and prevent a spacebar button click on key-up.</summary>
    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            _spacePressed = false;
            // Buttons activate on key-up, even if key-down was handled by transport.
            if (!IsTextInput(e.Source)) e.Handled = true;
        }
        if (LeftAlt(e))
        {
            _vm.IsLeftAltDown = false;
            if (_altZoomUsed) e.Handled = true;
            _altZoomUsed = false;
        }
        if (LeftShift(e)) _vm.IsLeftShiftDown = false;
    }

    private static bool IsTextInput(object? source) => source is TextBox || source is Visual visual && visual.GetVisualAncestors().Any(v => v is TextBox);

    /// <summary>Handle transport and editor shortcuts while leaving text inputs alone.</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _vm.IsBusy)
        {
            _vm.CancelOperation();
            e.Handled = true;
            return;
        }
        if (LeftAlt(e)) _vm.IsLeftAltDown = true;
        if (LeftShift(e)) _vm.IsLeftShiftDown = true;

        if (e.Key == Key.Space && !IsTextInput(e.Source))
        {
            e.Handled = true;
            if (!_spacePressed && e.KeyModifiers == KeyModifiers.None) _vm.Play();
            _spacePressed = true;
            return;
        }

        if (e.Handled || IsTextInput(e.Source) || !_vm.CanEdit) return;

        var control = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (control && e.Key is Key.S or Key.N or Key.O or Key.I)
        {
            // Consume the routed event before a dialog can yield to the menu.
            e.Handled = true;
            var saveAs = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            RunFileAction(e.Key switch
            {
                Key.S => () => SaveAsync(saveAs),
                Key.N => NewProjectAsync,
                Key.O => OpenProjectAsync,
                _ => ImportAudioAsync
            });
            return;
        }
        if (control && e.Key == Key.C) _vm.Copy();
        else if (control && e.Key == Key.X) _vm.Cut();
        else if (control && e.Key == Key.V) _vm.Paste();
        else if (control && e.Key == Key.Z)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) _vm.Redo();
            else _vm.Undo();
        }
        else if (control && e.Key == Key.Y) _vm.Redo();
        else if (e.Key == Key.S && !control) _vm.Split();
        else if (e.Key == Key.V && !control) _vm.SetTool(TimelineTool.Selection);
        else if (e.Key == Key.A && e.KeyModifiers == KeyModifiers.None) _vm.SetTool(TimelineTool.TrackSelectForward);
        else if (e.Key == Key.C && !control) _vm.SetTool(TimelineTool.Razor);
        else if (e.Key == Key.H && e.KeyModifiers == KeyModifiers.None) _vm.SetTool(TimelineTool.Hand);
        else if (e.Key is Key.Delete or Key.Back) _vm.Delete();
        else if (e.Key == Key.Home) _vm.Seek(0);
        else if (e.Key == Key.End) _vm.SkipToEnd();
        else return;
        e.Handled = true;
    }
}
