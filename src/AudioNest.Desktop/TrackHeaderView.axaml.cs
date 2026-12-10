using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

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

    /// <summary>Capture a slider adjustment and defer its commit until after Value updates.</summary>
    private void WireSlider(Slider slider, bool volume)
    {
        slider.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed || DataContext is not TrackHeaderViewModel track) return;
            if (volume) track.BeginVolumeAdjustment(); else track.BeginPanAdjustment();
        }, RoutingStrategies.Tunnel);

        void Finish()
        {
            // Let the slider publish its final Value before committing the captured gesture.
            // EndAdjustment clears preview state, so release plus capture-loss still commits once.
            var track = DataContext as TrackHeaderViewModel;
            Dispatcher.UIThread.Post(() => track?.EndAdjustment());
        }

        slider.AddHandler(PointerReleasedEvent, (_, _) => Finish(), RoutingStrategies.Tunnel, true);
        slider.AddHandler(PointerCaptureLostEvent, (_, _) => Finish(), RoutingStrategies.Direct, true);
    }
    
    /// <summary>Focus the track when its header is clicked.</summary>
    private void SelectTrack(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && DataContext is TrackHeaderViewModel track)
            track.Select();
    }
}
