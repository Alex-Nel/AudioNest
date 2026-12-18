using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace AudioNest.Desktop;

// Layout/scrolling converts between screen pixels and the frame-based view model.
public partial class MainWindow
{
    /// <summary>Keep inspector, meters, and timeline within usable window widths.</summary>
    private void UpdateResponsiveLayout()
    {
        var showInspector = Bounds.Width >= 1100;
        Inspector.IsVisible = showInspector;
        InspectorSplitter.IsVisible = showInspector;
        var column = EditorBody.ColumnDefinitions[Grid.GetColumn(Inspector)];
        column.MinWidth = showInspector ? 200 : 0;
        var minimumTimeline = TimelineMetrics.MinimumHeaderWidth + TimelineMetrics.MinimumViewportWidth;
        column.MaxWidth = showInspector ? Math.Min(TimelineMetrics.MaximumInspectorWidth, Math.Max(200, Bounds.Width - minimumTimeline - 5)) : 0;
        column.Width = new GridLength(showInspector ? Math.Clamp(_inspectorWidth, column.MinWidth, column.MaxWidth) : 0);
        EditorBody.ColumnDefinitions[1].Width = new GridLength(showInspector ? 5 : 0);
        // Clear the inspector's fixed-width constraints when the columns trade places.
        var timeline = EditorBody.ColumnDefinitions[Grid.GetColumn(TimelineArea)];
        timeline.MaxWidth = double.PositiveInfinity;
        timeline.MinWidth = minimumTimeline;
        timeline.Width = GridLength.Star;
        var meters = ToolbarGrid.ColumnDefinitions[4];
        meters.MinWidth = 140;
        meters.MaxWidth = Math.Max(140, Math.Min(360, Bounds.Width - 500));
        meters.Width = new GridLength(Math.Clamp(_meterWidth, meters.MinWidth, meters.MaxWidth));
        ToolbarGrid.ColumnDefinitions[2].MinWidth = 80;
    }

    private double MaximumTrackHeaderWidth => Math.Max(TimelineMetrics.MinimumHeaderWidth,
        Math.Min(TimelineMetrics.MaximumHeaderWidth, TimelineArea.Bounds.Width - TimelineMetrics.MinimumViewportWidth));

    /// <summary>Clamp a dragged header divider to preserve minimum timeline space.</summary>
    private void ResizeTrackHeaders(double width)
    {
        _trackHeaderWidth = Math.Clamp(width, TimelineMetrics.MinimumHeaderWidth, MaximumTrackHeaderWidth);
        UpdateTrackHeaderLayout();
    }

    /// <summary>Apply the same header width to ruler, tracks, and scrollbar rows.</summary>
    private void UpdateTrackHeaderLayout()
    {
        var width = Math.Clamp(_trackHeaderWidth, TimelineMetrics.MinimumHeaderWidth, MaximumTrackHeaderWidth);
        var column = new GridLength(width);
        TimelineRulerRow.ColumnDefinitions[0].Width = column;
        TimelineTracksRow.ColumnDefinitions[0].Width = column;
        TimelineScrollbarRow.ColumnDefinitions[0].Width = column;
        TrackHeadersWidthGrip.Margin = new Thickness(width - TrackHeadersWidthGrip.Width, 0, 0, 0);
    }

    /// <summary>Zoom around the visible playhead, or the viewport center if offscreen.</summary>
    public void ZoomAroundPlayhead(double multiplier)
    {
        var frame = _vm.Position;
        var screenX = (double)frame / _vm.Project.SampleRate * _vm.PixelsPerSecond - TimelineScroll.Offset.X;
        if (screenX < 0 || screenX > TimelineScroll.Viewport.Width) screenX = TimelineScroll.Viewport.Width / 2;
        ZoomAroundFrame(multiplier, frame, screenX);
    }

    /// <summary>Preserve a timeline frame at its screen position through zoom changes.</summary>
    private void ZoomAroundFrame(double multiplier, double frame, double screenX)
    {
        _vm.Zoom(multiplier);
        // Apply the new extent before assigning Offset, otherwise ScrollViewer
        // would clamp the requested anchor against the previous zoom's extent.
        UpdateLayout();
        var offset = (double)frame / _vm.Project.SampleRate * _vm.PixelsPerSecond - screenX;
        TimelineScroll.Offset = new Vector(Math.Max(0, offset), 0);
        SynchronizeTimeline();
    }

    /// <summary>Route wheel input to anchored zoom, vertical tracks, or horizontal time.</summary>
    private void OnTimelineWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_vm.IsLeftAltDown && e.Delta.Y != 0)
        {
            var screenX = Math.Clamp(e.GetPosition(TimelineScroll).X, 0, TimelineScroll.Viewport.Width);
            var frame = (TimelineScroll.Offset.X + screenX) / _vm.PixelsPerSecond * _vm.Project.SampleRate;
            ZoomAroundFrame(Math.Pow(1.2, Math.Clamp(e.Delta.Y, -8, 8)), frame, screenX);
            _altZoomUsed = true;
        }
        else
        {
            // Hidden synchronized scroll viewers do not provide native wheel
            // fallback. Scroll tracks vertically when possible, otherwise pan time.
            var vertical = Math.Max(0, TracksVerticalScroll.Extent.Height - TracksVerticalScroll.Viewport.Height);
            var overRuler = e.GetPosition(TimelineArea).Y < TimelineMetrics.RulerHeight;
            if (e.Delta.X == 0 && vertical > 0 && !overRuler && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                TracksVerticalScroll.Offset = new Vector(0, Math.Clamp(TracksVerticalScroll.Offset.Y - e.Delta.Y * 48, 0, vertical));
            else
            {
                var delta = e.Delta.X != 0 ? e.Delta.X : e.Delta.Y;
                var maximum = Math.Max(0, TimelineScroll.Extent.Width - TimelineScroll.Viewport.Width);
                TimelineScroll.Offset = new Vector(Math.Clamp(TimelineScroll.Offset.X - delta * 48, 0, maximum), 0);
            }
        }
        e.Handled = true;
    }

    /// <summary>Keep the clip canvas, ruler, and horizontal scrollbar at one offset.</summary>
    private void SynchronizeTimeline()
    {
        // Updating one scroll control raises events on the others; suppress that feedback loop.
        if (_synchronizingScroll) return;
        _synchronizingScroll = true;
        try
        {
            var width = TimelineScroll.Viewport.Width;
            _vm.SetTimelineViewportWidth(width);
            RulerScroll.Width = Math.Max(0, width);
            RulerScroll.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            RulerScroll.Offset = new Vector(TimelineScroll.Offset.X, 0);
            TimelineHorizontalBar.Maximum = Math.Max(0, TimelineScroll.Extent.Width - width);
            TimelineHorizontalBar.ViewportSize = width;
            TimelineHorizontalBar.LargeChange = Math.Max(1, width * 0.9);
            TimelineHorizontalBar.SmallChange = 50;
            TimelineHorizontalBar.Value = TimelineScroll.Offset.X;
            TimelineHorizontalBar.IsVisible = TimelineHorizontalBar.Maximum > 0.5;
        }
        finally { _synchronizingScroll = false; }
    }
}
