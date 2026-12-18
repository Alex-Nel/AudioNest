using AudioNest.Application;
using AudioNest.Domain;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace AudioNest.Desktop;

// Capture one gesture, preview it without edits, then commit once on a valid release.
public sealed partial class TimelineControl
{
    // Convert captured pointer deltas to project frames before preview or commit.
    private double _pressOffset;
    private double DragPixels => _pointer.X - _press.X + (_vm!.TimelineOffset - _pressOffset);

    private ClipSnap DragPosition() => _vm!.ResolveClipMove(_dragClip!,
        Math.Max(0, _dragClip!.Start + FrameDelta(DragPixels)), _bypassSnapping);
    private ClipTrimSnap TrimPosition() => _vm!.ResolveClipTrim(_dragClip!,
        (_gesture == Gesture.TrimStart ? _dragClip!.Start : _dragClip!.End) + FrameDelta(DragPixels),
        _gesture == Gesture.TrimStart, _bypassSnapping);

    /// <summary>Find the visible clip under the pointer, with a small edge-resize halo.</summary>
    private AudioClip? HitClip(Point point)
    {
        if (_vm is null || point.Y < 0) return null;

        var row = _vm.TrackIndexAt(point.Y);

        if (row < 0 || point.Y - _vm.TrackTop(row) < ClipTopInset ||
            point.Y - _vm.TrackTop(row) >= _vm.TrackHeight(_vm.DisplayProject.Tracks[row].Id) - ClipBottomInset)
            return null;

        var clips = Candidates(_vm.DisplayProject.Tracks[row], point.X, point.X);

        // Prefer the visible interior so a neighboring clip's resize halo cannot
        // steal clicks just inside an adjoining edge.
        AudioClip? halo = null;
        for (var i = clips.Length - 1; i >= 0; i--)
        {
            var clip = clips[i];
            var left = X(clip.Start);
            var right = Math.Max(X(clip.End), left + 2);
            if (point.X >= left && point.X < right) return clip;
            if (halo is null && point.X >= left - 3 && point.X <= right + 3) halo = clip;
        }
        return halo;
    }

    /// <summary>Choose an edge trim near either edge, otherwise move the clip.</summary>
    private Gesture GestureAt(AudioClip clip, double x)
    {
        var left = Math.Abs(x - X(clip.Start));
        var end = Math.Max(X(clip.End), X(clip.Start) + 2);
        var right = Math.Abs(x - end);
        if (Math.Min(left, right) > Math.Min(6, (end - X(clip.Start)) / 4)) return Gesture.Move;
        return left <= right ? Gesture.TrimStart : Gesture.TrimEnd;
    }

    /// <summary>Clamp a drag destination above or below all tracks to the nearest row.</summary>
    private int TargetRow(double y)
    {
        if (y < 0) return 0;
        var row = _vm!.TrackIndexAt(y);
        return row >= 0 ? row : _vm.Project.Tracks.Length - 1;
    }

    private void ResetDrag()
    {
        _dragClip = null;
        _dragging = false;
        _toggleSelectionOnClick = false;
    }

    private bool CanDrag(AudioClip clip) => !clip.Locked &&
        (_gesture != Gesture.Move || !_vm!.Project.Tracks.SelectMany(t => t.Clips)
            .Any(c => c.Locked && _vm.IsClipSelected(c.Id)));

    /// <summary>Capture the selected clip and defer all edits until pointer release.</summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_vm is null || _vm.IsHandTool || !_vm.CanEdit || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();

        _press = _pointer = e.GetPosition(this);
        _pressOffset = _vm.TimelineOffset;
        _hover = _press;
        ResetDrag();
        _bypassSnapping = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        var row = _vm.TrackIndexAt(_press.Y);
        if (row >= 0)
        {
            var track = _vm.Project.Tracks[row];
            var clip = HitClip(_press);
            if (clip is not null)
            {
                _gesture = _vm.IsTrackSelectForwardTool ? Gesture.Move : GestureAt(clip, _press.X);
                // A Shift-click still toggles selection, but a Shift-drag must
                // retain the selected anchor/group so snapping can be inverted.
                _toggleSelectionOnClick = _vm.IsSelectionTool && _vm.IsLeftShiftDown &&
                    _vm.IsClipSelected(clip.Id) && CanDrag(clip);
            }

            if (clip is null) _vm.ClearSelection(track.Id);
            else if (_vm.IsTrackSelectForwardTool) _vm.SelectForward(track, clip);
            else _vm.Select(track.Id, clip.Id, _vm.IsSelectionTool && _vm.IsLeftShiftDown && !_toggleSelectionOnClick, preserveGroup: _vm.IsClipSelected(clip.Id), focusTrack: false);

            if (_vm.IsRazorTool)
            {
                if (clip is not null) _vm.SplitAt(clip.Id, Frame(_press.X));
                e.Handled = true;
                return;
            }

            _dragClip = clip;
            if (clip is not null && !_vm.IsClipSelected(clip.Id))
            {
                e.Handled = true;
                return;
            }

            if (clip is not null && !CanDrag(clip))
            {
                _dragClip = null;
                e.Handled = true;
                return;
            }

            if (clip is not null) e.Pointer.Capture(this);
        }

        else _vm.ClearSelection();

        // Deliberately never seek here: only the ruler owns cursor gestures.
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = null;
        UpdateRazorGuide();
    }

    /// <summary>Update the drag preview or hover cursor without committing metadata.</summary>
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragClip is null || e.Pointer.Captured != this)
        {
            var point = e.GetPosition(this);
            _hover = point;
            UpdateToolCursor();
            UpdateRazorGuide();
            return;
        }

        _pointer = e.GetPosition(this);
        _hover = _pointer;
        _bypassSnapping = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        // Preserve the normal click threshold, but allow single-frame drags
        // when each frame has its own pixel.
        var precise = _vm!.PixelsPerSecond >= _vm.Project.SampleRate;
        _dragging = _dragging || Math.Abs(DragPixels) > 4 || Math.Abs(_pointer.Y - _press.Y) > 4 ||
            (precise && FrameDelta(DragPixels) != 0);
        Refresh();
    }

    private static readonly Cursor RazorCursor = new(StandardCursorType.Cross);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor TrimCursor = new(StandardCursorType.SizeWestEast);
    private static Cursor? _forwardCursor;

    private Cursor CreateForwardCursor()
    {
        if (this.FindResource("IconTrackSelectForward") is not Geometry icon) return RazorCursor;

        // Outline the toolbar glyph for contrast over waveforms. The leading
        // bar marks the exact timeline position used for hit testing.
        using var bitmap = new RenderTargetBitmap(new PixelSize(24, 24));
        using (var drawing = bitmap.CreateDrawingContext())
        {
            drawing.DrawGeometry(null, new Pen(Brushes.White, 2, lineJoin: PenLineJoin.Round), icon);
            drawing.DrawGeometry(Brushes.Black, null, icon);
        }
        return new Cursor(bitmap, new PixelPoint(3, 12));
    }

    private void UpdateToolCursor()
    {
        Cursor = _vm?.Tool switch
        {
            TimelineTool.Hand => HandCursor,
            TimelineTool.TrackSelectForward => _forwardCursor ??= CreateForwardCursor(),
            TimelineTool.Razor => RazorCursor,
            TimelineTool.Selection when _hover is { } point && HitClip(point) is { Locked: false } clip &&
                GestureAt(clip, point.X) != Gesture.Move => TrimCursor,
            _ => Cursor.Default
        };
    }

    /// <summary>Commit one trim or group move, or toggle a Shift-click selection.</summary>
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.InitialPressMouseButton != MouseButton.Left) return;

        if (_vm is not null && _dragging && _dragClip is not null && _vm.Project.Tracks.Length > 0)
        {
            _pointer = e.GetPosition(this);
            _bypassSnapping = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

            if (_gesture != Gesture.Move) _vm.Trim(_dragClip.Id, TrimPosition().Frame, _gesture == Gesture.TrimStart);
            else
            {
                var row = TargetRow(_pointer.Y);
                var track = _vm.Project.Tracks[row];
                _vm.Move(_dragClip.Id, track.Id, DragPosition().Start);
                _vm.Select(ProjectEdits.FindTrack(_vm.Project, _dragClip.Id).Id, _dragClip.Id, preserveGroup: true);
            }
        }
        else if (_vm is not null && _dragClip is not null && _toggleSelectionOnClick)
            _vm.Select(ProjectEdits.FindTrack(_vm.Project, _dragClip.Id).Id, _dragClip.Id, additive: true, focusTrack: false);

        ResetDrag();
        e.Pointer.Capture(null);
        Refresh();
    }

    /// <summary>Discard an interrupted gesture without making an edit.</summary>
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        ResetDrag();
        Refresh();
    }

    /// <summary>Build a menu for the track, clip, and timeline frame under the pointer.</summary>
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        ContextMenu?.Close();
        ContextMenu = null;
        e.Handled = true;

        if (_vm is null || _vm.IsHandTool || !_vm.CanEdit || !e.TryGetPosition(this, out var point) || point.Y < 0) return;
        var row = _vm.TrackIndexAt(point.Y);
        if (row < 0)
        {
            _vm.ClearSelection();
            return;
        }

        var track = _vm.Project.Tracks[row];
        var clip = HitClip(point);
        if (clip is null) _vm.ClearSelection(track.Id);
        else _vm.Select(track.Id, clip.Id, preserveGroup: _vm.IsClipSelected(clip.Id));

        ContextMenu = TimelineContextMenus.Clip(_vm, track.Id, clip, Frame(point.X));
        ContextMenu.Open(this);
    }
}
