using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AudioNest.Desktop;

public partial class AudioDevicesWindow : Window
{
    private readonly AudioDeviceOptionsViewModel _vm;
    public AudioDevicesWindow(AudioDeviceOptionsViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
    }
    private void InputModeClick(object? sender, RoutedEventArgs e) => _vm.MonoInput = sender == InputMonoButton;
    private void OutputModeClick(object? sender, RoutedEventArgs e) => _vm.MonoOutput = sender == OutputMonoButton;
    private void RefreshClick(object? sender, RoutedEventArgs e) => _vm.Refresh();
    private void CancelClick(object? sender, RoutedEventArgs e) => Close();
    private void ApplyClick(object? sender, RoutedEventArgs e)
    {
        if (_vm.Apply()) Close();
    }
}
