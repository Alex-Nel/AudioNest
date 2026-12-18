using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace AudioNest.Desktop;

/// <summary>Independent overlay: clock ticks never force waveform geometry to be redrawn.</summary>
public sealed class PlayheadControl : Control
{
    private MainViewModel? _vm;
    public bool IsRulerMarker { get; set; }

    /// <summary>Subscribe to lightweight clock ticks rather than clip-canvas redraws.</summary>
    public PlayheadControl()
    {
        DataContextChanged += (_, _) => Bind();
        AttachedToVisualTree += (_, _) => Bind();
        DetachedFromVisualTree += (_, _) => { if (_vm is not null) _vm.ClockChanged -= Refresh; };
    }

    /// <summary>Rebind the overlay to its current view model's clock event.</summary>
    private void Bind()
    {
        if (_vm is not null) _vm.ClockChanged -= Refresh;
        _vm = DataContext as MainViewModel;
        if (_vm is not null) _vm.ClockChanged += Refresh;
        Refresh();
    }

    private void Refresh() => InvalidateVisual();

    /// <summary>Draw the current frame as one vertical timeline guide.</summary>
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_vm is null) return;
        var x = _vm.Position * (_vm.PixelsPerSecond / _vm.Project.SampleRate) - _vm.TimelineOffset;
        if (x < -3 || x > Bounds.Width + 3) return;
        var brush = TimelinePalette.For(_vm).Accent;
        var width = IsRulerMarker ? 6 : 1.5;
        context.FillRectangle(brush, new Rect(x - width / 2, 0, width, Bounds.Height));
    }
}
