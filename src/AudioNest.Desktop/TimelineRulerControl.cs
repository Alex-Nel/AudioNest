using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace AudioNest.Desktop;

/// <summary>The only pointer surface allowed to move the playhead; capture supports scrubbing.</summary>
public sealed class TimelineRulerControl : Control
{
    private MainViewModel? _vm;
    private bool _scrubbing;
    private double _offset;
    private double _scale;
    private bool _dark;

    /// <summary>Tick labels follow the viewport and zoom. A separate overlay follows playback.</summary>
    public TimelineRulerControl()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.SizeWestEast);
        DataContextChanged += (_, _) => Bind();
        AttachedToVisualTree += (_, _) => Bind();
        DetachedFromVisualTree += (_, _) => Unbind();
    }

    /// <summary>Detach event handlers when the ruler leaves the visual tree.</summary>
    private void Unbind()
    {
        if (_vm is null) return;
        _vm.TimelineChanged -= RefreshScale;
    }

    /// <summary>Rebind ruler updates to the current timeline view model.</summary>
    private void Bind()
    {
        Unbind();
        _vm = DataContext as MainViewModel;
        if (_vm is not null) _vm.TimelineChanged += RefreshScale;
        _scale = 0;
        RefreshScale();
    }

    // Waveform tiles, selection and recording previews do not change ruler labels.
    private void RefreshScale()
    {
        if (_vm is null || (_scale == _vm.PixelsPerSecond && _offset == _vm.TimelineOffset && _dark == _vm.IsDarkMode)) return;
        _offset = _vm.TimelineOffset;
        _scale = _vm.PixelsPerSecond;
        _dark = _vm.IsDarkMode;
        Refresh();
    }

    private void Refresh() => InvalidateVisual();

    /// <summary>Choose a readable 1/2/5 tick interval for the current zoom level.</summary>
    internal static double TickStep(double pixelsPerSecond)
    {
        var ideal = (pixelsPerSecond > TimelineMetrics.DetailZoom ? 88 : 64) / pixelsPerSecond;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(ideal)));
        var fraction = ideal / magnitude;
        return (fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10) * magnitude;
    }

    // Use the same viewport-relative grid for both surfaces. Increment a local
    // pixel distance rather than repeatedly adding tiny fractions to a long time.
    internal static IEnumerable<(double X, double Seconds)> Ticks(MainViewModel vm, double width)
    {
        var step = TickStep(vm.PixelsPerSecond);
        var spacing = step * vm.PixelsPerSecond;
        var first = Math.Floor(vm.TimelineOffset / spacing);
        var left = first * spacing - vm.TimelineOffset;
        for (var i = 0; left + i * spacing <= width; i++)
            yield return (left + i * spacing, (first + i) * step);
    }

    /// <summary>Draw visible time ticks.</summary>
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_vm is null) return;
        var palette = TimelinePalette.For(_vm);
        context.FillRectangle(palette.Alternate, new Rect(Bounds.Size));
        var grid = new Pen(palette.Grid, 1);
        var format = _vm.PixelsPerSecond > TimelineMetrics.DetailZoom ? "0.000" : "0.###";
        foreach (var (x, second) in Ticks(_vm, Bounds.Width))
        {
            context.DrawLine(grid, new Point(x, 23), new Point(x, Bounds.Height));
            TimelineControl.Text(context, second.ToString(format, CultureInfo.CurrentCulture) + " s",
                new Point(x + 5, 5), palette.Muted, 11);
        }

        context.DrawLine(grid, new Point(0, Bounds.Height - 1), new Point(Bounds.Width, Bounds.Height - 1));
    }

    /// <summary>Translate a ruler pixel into a frame for the view model's seek policy.</summary>
    private void Seek(Point point)
    {
        if (_vm is null) return;
        _vm.SeekFromRuler(_vm.TimelineFrame(point.X));
    }

    /// <summary>Begin captured playhead scrubbing on a left-button press.</summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_vm is null || !_vm.CanEdit || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        _scrubbing = true;
        Seek(e.GetPosition(this));
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    /// <summary>Continue seeking only while the ruler owns pointer capture.</summary>
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_scrubbing && e.Pointer.Captured == this) { Seek(e.GetPosition(this)); e.Handled = true; }
    }

    /// <summary>Finish a scrub at the release position and relinquish capture.</summary>
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_scrubbing) return;
        Seek(e.GetPosition(this));
        _scrubbing = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _scrubbing = false;
    }
}
