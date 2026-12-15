using Avalonia.Controls;
using Avalonia.Input;

namespace AudioNest.Desktop;

public partial class TrackHeaderView : UserControl
{
    /// <summary>Connect volume, balance, and resize gestures to a stable track header.</summary>
    public TrackHeaderView()
    {
        InitializeComponent();
        WireSlider(VolumeSlider, true);
        WireSlider(PanSlider, false);
        TrackResizeGrip.DragDelta += (_, e) =>
        {
            if (DataContext is not TrackHeaderViewModel track) return;
            // Thumb deltas are relative to its current layout, not the last event.
            track.Resize(Bounds.Height + e.Vector.Y);
        };
    }

    private void WireSlider(Slider slider, bool volume) => SliderAdjustment.Wire(slider, this,
        context =>
        {
            if (context is not TrackHeaderViewModel track) return;
            if (volume) track.BeginVolumeAdjustment(); else track.BeginPanAdjustment();
        },
        context => (context as TrackHeaderViewModel)?.EndAdjustment());
    
    /// <summary>Focus the track when its header is clicked.</summary>
    private void SelectTrack(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && DataContext is TrackHeaderViewModel track)
            track.Select();
    }
}
