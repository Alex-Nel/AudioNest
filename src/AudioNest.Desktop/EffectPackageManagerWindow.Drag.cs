using AudioNest.Domain;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AudioNest.Desktop;

public sealed partial class EffectPackageManagerWindow
{
    private Guid? _draggedId;
    private Guid? _beforeId;
    private int _dragRevision;
    private Point _press;
    private Point _position;
    private IPointer? _pointer;
    private bool _dragging;
    private DispatcherTimer? _scrollTimer;

    /// <summary>Attach pointer capture and automatic scrolling to the package list.</summary>
    private void InitializeDragging()
    {
        _scrollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => AutoScroll());
        _scrollTimer.Stop();
        _list.AddHandler(PointerPressedEvent, BeginDrag, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => CancelDrag();
    }

    /// <summary>Capture the selected package ID and library revision at pointer press.</summary>
    private void BeginDrag(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Control source) return;
        var item = source.GetVisualAncestors().Prepend(source).OfType<ListBoxItem>().FirstOrDefault();

        if (item?.DataContext is not EffectPackageDefinition package) return;
        CancelDrag();

        _list.SelectedItem = package;
        _list.Focus();

        _draggedId = package.Id;
        _dragRevision = _main.Packages.Revision;
        _press = _position = e.GetPosition(_listHost);
        _pointer = e.Pointer;

        e.Pointer.Capture(this);
        e.Handled = true;
    }

    /// <summary>Reject stale drags after list filtering or library revision changes.</summary>
    private bool ValidDrag() => IsVisible && _pointer?.Captured == this && _draggedId is not null && _dragRevision == _main.Packages.Revision &&
        _visible.Any(p => p.Id == _draggedId);
    
    private bool InsideList() => new Rect(_listHost.Bounds.Size).Contains(_position);
    
    /// <summary>Start reordering only after moving beyond the click threshold.</summary>
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_draggedId is null || e.Pointer.Captured != this) return;
        if (!ValidDrag()) { CancelDrag(); return; }

        _position = e.GetPosition(_listHost);
        if (!_dragging && (Math.Abs(_position.X - _press.X) > 4 || Math.Abs(_position.Y - _press.Y) > 4))
        {
            _dragging = true;
            _scrollTimer!.Start();
        }
        if (_dragging) UpdateDestination();
        e.Handled = true;
    }

    private ListBoxItem[] Rows() => _list.GetVisualDescendants().OfType<ListBoxItem>()
        .Where(r => r.IsEffectivelyVisible && r.DataContext is EffectPackageDefinition p && _visible.Any(v => v.Id == p.Id))
        .OrderBy(r => r.TranslatePoint(default, _listHost)!.Value.Y).ToArray();

    /// <summary>Find the nearest insertion boundary and draw its guide.</summary>
    private void UpdateDestination()
    {
        var rows = Rows();
        foreach (var row in rows) row.Classes.Set("dragging", ((EffectPackageDefinition)row.DataContext!).Id == _draggedId);
        _indicator.IsVisible = false;
        if (!InsideList() || rows.Length == 0) return;

        var boundary = _visible.Length;
        double guide = 0;
        foreach (var row in rows)
        {
            var top = row.TranslatePoint(default, _listHost)!.Value.Y;
            var index = Array.FindIndex(_visible, p => p.Id == ((EffectPackageDefinition)row.DataContext!).Id);
            boundary = index + 1;
            guide = top + row.Bounds.Height;
            if (_position.Y >= top + row.Bounds.Height / 2) continue;
            boundary = index;
            guide = top;
            break;
        }

        // Convert the filtered boundary to a stable ID in the full library order.
        _beforeId = boundary < _visible.Length ? _visible[boundary].Id : null;
        var source = Array.FindIndex(_visible, p => p.Id == _draggedId);
        var destination = boundary > source ? boundary - 1 : boundary;
        _indicator.Margin = new Thickness(2, Math.Clamp(guide, 0, Math.Max(0, _listHost.Bounds.Height - 2)), 2, 0);
        _indicator.IsVisible = source != destination;
    }

    /// <summary>Scroll near list edges while maintaining the current insertion guide.</summary>
    private void AutoScroll()
    {
        if (!_dragging || !ValidDrag()) { CancelDrag(); return; }
        if (!InsideList()) { _indicator.IsVisible = false; return; }
        var scroll = _list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scroll is not null)
        {
            var delta = _position.Y < 28 ? -18 : _position.Y > _listHost.Bounds.Height - 28 ? 18 : 0;
            scroll.Offset = new Vector(0, Math.Clamp(scroll.Offset.Y + delta, 0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
        }
        UpdateDestination();
    }

    /// <summary>Publish one library reorder only for a valid changed destination.</summary>
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_draggedId is not { } id || e.InitialPressMouseButton != MouseButton.Left) return;
        _position = e.GetPosition(_listHost);
        var commit = _dragging && ValidDrag() && InsideList();
        if (commit) UpdateDestination();
        commit &= _indicator.IsVisible;
        var before = _beforeId;
        CancelDrag();
        if (commit)
        {
            try { _main.Packages.MoveBefore(id, before); _status.Text = ""; }
            catch (Exception ex) { _status.Text = ex.Message; }
        }
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        CancelDrag();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _draggedId is not null) { CancelDrag(); e.Handled = true; }
        base.OnKeyDown(e);
    }
    
    /// <summary>Release capture and clear transient row/guide state.</summary>
    private void CancelDrag()
    {
        var pointer = _pointer;
        _draggedId = null;
        _pointer = null;
        _beforeId = null;
        _dragging = false;
        _scrollTimer?.Stop();
        _indicator.IsVisible = false;
        foreach (var row in _list.GetVisualDescendants().OfType<ListBoxItem>()) row.Classes.Remove("dragging");
        if (pointer?.Captured == this) pointer.Capture(null);
    }
}
