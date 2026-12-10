using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AudioNest.Desktop;

public partial class SampleRateWindow : Window
{
    private readonly SampleRateViewModel _vm;

    /// <summary>Populate preset and custom-rate controls from the current project clock.</summary>
    public SampleRateWindow(int currentRate)
    {
        InitializeComponent();
        DataContext = _vm = new SampleRateViewModel(currentRate);
    }

    /// <summary>Toggle the presets dropdown while keeping keyboard focus in the rate field.</summary>
    private void PresetsClick(object? sender, RoutedEventArgs e)
    {
        SampleRateBox.Focus();
        SampleRateBox.IsDropDownOpen = !SampleRateBox.IsDropDownOpen;
    }

    private void CancelClick(object? sender, RoutedEventArgs e) => Close(null);
    
    /// <summary>Return a valid new rate to the caller without changing the project here.</summary>
    private void ApplyClick(object? sender, RoutedEventArgs e)
    {
        if (_vm.CanApply) Close(_vm.SampleRate);
    }
}
