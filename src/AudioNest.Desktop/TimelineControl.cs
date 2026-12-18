using System.Globalization;
using AudioNest.Application;
using AudioNest.Domain;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AudioNest.Desktop;

/// <summary>Clip-only canvas. Ruler gestures and track controls are separate hit-test surfaces.</summary>
public sealed partial class TimelineControl : Decorator
{
    private const double ClipHeaderHeight = 24;
    // The track separator occupies the last two raster rows. Compensate at
    // the top so the visible clear gap on either side of that line matches.
    private const double ClipTopInset = 6;
    private const double ClipBottomInset = 8;
    private static Rect ClipBounds(double x, double top, double width, double trackHeight) => new(x, top + ClipTopInset, Math.Max(2, width), trackHeight - ClipTopInset - ClipBottomInset);
    private MainViewModel? _vm;
    private AudioClip? _dragClip;
    private Point _press;
    private Point _pointer;
    private Point? _hover;
    private readonly TranslateTransform _guidePosition = new();
    private readonly Border _razorGuide = new()
    {
        Width = 1,
        Opacity = 0.55,
        IsVisible = false,
        IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top
    };
    private bool _dragging;
    private bool _bypassSnapping;
    private bool _toggleSelectionOnClick;
    private Rect _viewport;
    private Rect _lastViewport;
    private double _lastZoom;
    private AudioProject? _lastProject;
    private enum Gesture { Move, TrimStart, TrimEnd }
    private Gesture _gesture;

    /// <summary>Subscribe to view-model changes while the canvas is attached.</summary>
    public TimelineControl()
    {
        Focusable = true;
        ClipToBounds = true;
        // Move a separate visual so hovering never repaints the waveforms.
        _razorGuide.RenderTransform = _guidePosition;
        Child = _razorGuide;
        DataContextChanged += (_, _) => Bind();
        DetachedFromVisualTree += (_, _) => { if (_vm is not null) _vm.TimelineChanged -= Refresh; };
        AttachedToVisualTree += (_, _) => Bind();
        EffectiveViewportChanged += (_, e) =>
        {
            // Scrolling can move a different frame under a stationary pointer.
            if (_hover is { } point) _hover = point + (e.EffectiveViewport.Position - _viewport.Position);
            _viewport = e.EffectiveViewport;
            Refresh();
        };
        ContextRequested += OnContextRequested;
    }

    /// <summary>Rebind redraw events when the control's data context changes.</summary>
    private void Bind()
    {
        if (_vm is not null) _vm.TimelineChanged -= Refresh;
        _vm = DataContext as MainViewModel;
        if (_vm is not null) _vm.TimelineChanged += Refresh;
        Refresh();
    }

    private void Refresh()
    {
        if (_dragClip is null) UpdateToolCursor();
        UpdateRazorGuide();
        InvalidateVisual();
    }

    private void UpdateRazorGuide()
    {
        if (_vm is { IsRazorTool: true, CanEdit: true } vm && _hover is { } point &&
            HitClip(point) is { } clip)
        {
            // Match SplitAt's frame rounding and exclude the two existing boundaries.
            var frame = Frame(point.X);
            if (frame > clip.Start && frame < clip.End)
            {
                var row = vm.TrackIndexAt(point.Y);
                _guidePosition.X = X(frame) - _razorGuide.Width / 2;
                _guidePosition.Y = vm.TrackTop(row) + ClipTopInset;
                _razorGuide.Height = vm.TrackHeight(vm.DisplayProject.Tracks[row].Id) - ClipTopInset - ClipBottomInset;
                _razorGuide.Background = TimelinePalette.For(vm).Text;
                _razorGuide.IsVisible = true;
                return;
            }
        }
        _razorGuide.IsVisible = false;
    }
    private double X(long frame) => (double)frame / _vm!.DisplayProject.SampleRate * _vm.PixelsPerSecond;
    private long Frame(double x) => Math.Max(0, (long)Math.Round(x / _vm!.PixelsPerSecond * _vm.Project.SampleRate));
    private long FrameDelta(double pixels) => (long)Math.Round(pixels / _vm!.PixelsPerSecond * _vm.Project.SampleRate);

    /// <summary>Paint the visible track grid, clip waveforms, recording, and gesture guides.</summary>
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var vm = _vm;
        if (vm is null) return;
        var trim = _dragging && _dragClip is not null && _gesture != Gesture.Move ? TrimPosition() : (ClipTrimSnap?)null;
        var palette = TimelinePalette.For(vm);
        var visible = _viewport.Width > 0 ? _viewport : new Rect(Bounds.Size);
        var project = vm.DisplayProject;
        if (visible != _lastViewport || _lastZoom != vm.PixelsPerSecond || !ReferenceEquals(project, _lastProject))
        {
            vm.DiscardPendingColumns();
            _lastViewport = visible;
            _lastZoom = vm.PixelsPerSecond;
            _lastProject = project;
        }

        // Paint only visible rows/grid columns; the canvas can be much larger than the viewport.
        context.FillRectangle(palette.Surface, new Rect(Bounds.Size));
        for (var i = 1; i < project.Tracks.Length; i += 2)
        {
            var top = vm.TrackTop(i);
            var height = vm.TrackHeight(project.Tracks[i].Id);
            if (top + height >= visible.Top && top <= visible.Bottom)
                context.FillRectangle(palette.Alternate, new Rect(0, top, Bounds.Width, height));
        }

        var gridPen = new Pen(palette.Grid, 1);
        var step = TimelineRulerControl.TickStep(vm.PixelsPerSecond);
        var first = Math.Floor(visible.Left / vm.PixelsPerSecond / step) * step;

        for (var seconds = first; seconds <= visible.Right / vm.PixelsPerSecond; seconds += step)
        {
            var x = seconds * vm.PixelsPerSecond;
            context.DrawLine(gridPen, new Point(x, 0), new Point(x, Bounds.Height));
        }

        for (var i = 0; i < project.Tracks.Length; i++)
        {
            var track = project.Tracks[i];
            var top = vm.TrackTop(i);
            var height = vm.TrackHeight(track.Id);
            if (top + height < visible.Top || top > visible.Bottom) continue;
            context.DrawLine(gridPen, new Point(0, top + height - 1), new Point(Bounds.Width, top + height - 1));

            foreach (var original in track.Clips)
            {
                var clip = trim is { } preview && _dragClip?.Id == original.Id ? vm.PreviewTrim(original, preview.Frame, _gesture == Gesture.TrimStart) : original;
                var rect = ClipBounds(X(clip.Start), top, X(clip.End) - X(clip.Start), height);

                if (!rect.Intersects(visible)) continue;

                using (context.PushClip(rect))
                {
                    var selected = vm.IsClipSelected(clip.Id);
                    context.FillRectangle(selected ? palette.ClipSelected : palette.Clip, rect);
                    DrawClipHeader(context, rect, palette, selected);
                    context.DrawRectangle(new Pen(selected ? palette.Accent : palette.Grid, selected ? 2 : 1), rect.Deflate(0.5));
                    if (selected && !clip.Locked && vm.IsSelectionTool && rect.Width >= 12)
                    {
                        context.DrawLine(new Pen(palette.Accent, 2), new Point(rect.Left + 4, rect.Y + 42), new Point(rect.Left + 4, rect.Bottom - 18));
                        context.DrawLine(new Pen(palette.Accent, 2), new Point(rect.Right - 4, rect.Y + 42), new Point(rect.Right - 4, rect.Bottom - 18));
                    }
                    var clipGain = clip.Volume * (clip.Effects.FirstOrDefault(e => e.Kind == EffectKind.Gain)?.Value ?? 1);
                    var label = $"{clip.Name}  ·  {20 * Math.Log10(Math.Max(0.0001, clipGain)):0.0} dB";
                    if (clip.Muted) label += "  · MUTED";
                    if (clip.Locked) label += "  · LOCKED";
                    if (clip.Effects.Any(e => e.Kind == EffectKind.HardLimiter)) label += "  · LIM";
                    Text(context, label, new Point(Math.Max(rect.X + 8, visible.Left + 8), rect.Y + 4), palette.Text, 11);
                    var peaks = vm.Waveform(clip.AssetId);
                    var pen = new Pen(palette.Wave, 1);
                    var center = rect.Y + 30 + (rect.Height - 30) / 2;
                    var amplitude = Math.Max(8, (rect.Height - 44) / 2);
                    var waveform = WaveformBounds(rect);

                    // Waveforms use cached source extrema, not the post-effect output.
                    var firstPixel = Math.Max(0, Math.Floor(visible.Left - rect.X));
                    var lastPixel = Math.Min(rect.Width, visible.Right - rect.X);
                    using (context.PushClip(waveform))
                    {
                        for (var pixel = firstPixel; pixel < lastPixel; pixel += 2)
                        {
                            var from = clip.SourceOffset + (long)(pixel / rect.Width * clip.Length);
                            var to = Math.Min(clip.SourceOffset + clip.Length,
                                clip.SourceOffset + (long)((pixel + 2) / rect.Width * clip.Length) + 1);
                            var peak = peaks.Peak(from, to, track.Layout == TrackChannelLayout.Mono);
                            var x = rect.X + pixel;
                            DrawWaveformColumn(context, pen, waveform, x, center, amplitude, peak.Minimum, peak.Maximum);
                        }
                    }
                }
            }
        }

        DrawRecording(context, vm, palette, visible);

        // Drag outlines and snap guides are presentation-only until pointer release.
        if (trim?.Target is { } trimTarget)
            context.DrawLine(new Pen(palette.Accent, 1), new Point(X(trimTarget), 0), new Point(X(trimTarget), Bounds.Height));

        if (project.Duration == 0 && !vm.IsRecording)
        {
            var hint = new FormattedText("Import audio or record a take to begin.", CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI, sans-serif"), 13, palette.Muted);
            var trackHeight = project.Tracks.Length > 0
                ? vm.TrackHeight(project.Tracks[0].Id) : TimelineMetrics.TrackHeight;

            // Center the measured text in the first track, including after a row resize.
            context.DrawText(hint, new Point(visible.Left + 24, (trackHeight - hint.Height) / 2));
        }

        if (_dragging && _gesture == Gesture.Move && _dragClip is not null && vm.Project.Tracks.Length > 0)
        {
            var snap = DragPosition();
            var row = TargetRow(_pointer.Y);
            var moved = vm.PreviewMove(_dragClip.Id, vm.Project.Tracks[row].Id, snap.Start);
            for (var i = 0; i < moved.Tracks.Length; i++)
                foreach (var clip in moved.Tracks[i].Clips.Where(c => vm.IsClipSelected(c.Id)))
                    context.DrawRectangle(new Pen(palette.Accent, 2),
                        ClipBounds(X(clip.Start), vm.TrackTop(i), X(clip.Length), vm.TrackHeight(moved.Tracks[i].Id)));
            if (snap.Target is { } target)
                context.DrawLine(new Pen(palette.Accent, 1), new Point(X(target), 0), new Point(X(target), Bounds.Height));
        }
    }

    /// <summary>Draw a separated title strip inside a clip's visible bounds.</summary>
    private static void DrawClipHeader(DrawingContext context, Rect rect, TimelinePalette palette, bool selected)
    {
        context.FillRectangle(selected ? palette.ClipHeaderSelected : palette.ClipHeader,
            new Rect(rect.X, rect.Y, rect.Width, Math.Min(ClipHeaderHeight, rect.Height)));
        var y = rect.Y + ClipHeaderHeight - 0.5;
        context.DrawLine(new Pen(palette.Grid, 1), new Point(rect.Left, y), new Point(rect.Right, y));
    }

    /// <summary>Reserve the clip title strip and border outside the waveform area.</summary>
    private static Rect WaveformBounds(Rect clip) => new(clip.Left + 2, clip.Top + ClipHeaderHeight + 1,
        Math.Max(0, clip.Width - 4), Math.Max(0, clip.Height - ClipHeaderHeight - 3));

    /// <summary>Draw a source peak column clipped to the waveform's visible region.</summary>
    private static void DrawWaveformColumn(DrawingContext context, Pen pen, Rect bounds, double x, double center, double amplitude, float minimum, float maximum)
    {
        // Bound coordinates too: over-full-scale peaks must never produce huge
        // drawing primitives. The clip also contains stroke caps/antialiasing.
        context.DrawLine(pen, new Point(x, Math.Clamp(center - maximum * amplitude, bounds.Top, bounds.Bottom)),
            new Point(x, Math.Clamp(center - minimum * amplitude + 1, bounds.Top, bounds.Bottom)));
    }

    /// <summary>Paint the in-progress take from its lightweight peak snapshot.</summary>
    private void DrawRecording(DrawingContext context, MainViewModel vm, TimelinePalette palette, Rect visible)
    {
        var snapshot = vm.LiveRecording;
        var row = vm.TrackIndex(vm.RecordingTrackId);
        if (snapshot is null || row < 0) return;
        var rect = ClipBounds(X(vm.RecordingStart), vm.TrackTop(row), X(snapshot.Frames), vm.TrackHeight(vm.RecordingTrackId));
        if (!rect.Intersects(visible)) return;

        using (context.PushClip(rect))
        {
            context.FillRectangle(palette.ClipSelected, rect);
            DrawClipHeader(context, rect, palette, selected: true);
            context.DrawRectangle(new Pen(Brushes.IndianRed, 2), rect.Deflate(0.5));
            Text(context, "● Recording…", new Point(Math.Max(rect.X + 8, visible.Left + 8), rect.Y + 4), palette.Text, 11);
            var center = rect.Y + 30 + (rect.Height - 30) / 2;
            var amplitude = Math.Max(8, (rect.Height - 44) / 2);
            var waveform = WaveformBounds(rect);
            var pen = new Pen(palette.Wave, 1);

            using (context.PushClip(waveform))
            {
                for (var pixel = Math.Max(0, Math.Floor(visible.Left - rect.Left)); pixel < Math.Min(rect.Width, visible.Right - rect.Left); pixel += 2)
                {
                    var from = (int)(pixel / vm.PixelsPerSecond * snapshot.SampleRate / snapshot.FramesPerPeak);
                    var to = (int)((pixel + 2) / vm.PixelsPerSecond * snapshot.SampleRate / snapshot.FramesPerPeak) + 1;
                    var min = 0f;
                    var max = 0f;
                    for (var i = from; i < Math.Min(to, snapshot.Peaks.Length); i++)
                    {
                        min = Math.Min(min, snapshot.Peaks[i].Minimum);
                        max = Math.Max(max, snapshot.Peaks[i].Maximum);
                    }
                    DrawWaveformColumn(context, pen, waveform, rect.X + pixel, center, amplitude, min, max);
                }
            }
        }
    }

    /// <summary>Draw a culture-aware label with the shared timeline typeface.</summary>
    internal static void Text(DrawingContext context, string value, Point point, IBrush brush, double size)
    {
        var text = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI, sans-serif"), size, brush);
        context.DrawText(text, point);
    }
}
