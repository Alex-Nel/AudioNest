using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AudioNest.Desktop;

internal static class SliderAdjustment
{
    public static void Wire(Slider slider, Control owner, Action<object?> begin, Action<object?> end)
    {
        slider.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed) begin(owner.DataContext);
        }, RoutingStrategies.Tunnel);

        void Finish()
        {
            // Capture the current editor, but wait for the slider's final Value update.
            // EndAdjustment clears preview state so release and capture loss commit only once.
            var context = owner.DataContext;
            Dispatcher.UIThread.Post(() => end(context));
        }

        slider.AddHandler(InputElement.PointerReleasedEvent, (_, _) => Finish(), RoutingStrategies.Tunnel, true);
        slider.AddHandler(InputElement.PointerCaptureLostEvent, (_, _) => Finish(), RoutingStrategies.Direct, true);
    }
}
