using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using AudioNest.Domain;

namespace AudioNest.Desktop;

public partial class ClipInspectorView : UserControl
{
    /// <summary>Apply a track layout choice, reverting optimistic radio state if rejected.</summary>
    private void TrackLayoutClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { DataContext: ClipPropertiesViewModel properties } button) return;
        if (button == TrackMonoButton) properties.IsMono = true;
        else properties.IsStereo = true;
        // A rejected edit leaves the bound value unchanged, so binding equality
        // checks alone cannot undo the radio button's optimistic local toggle.
        TrackMonoButton.SetCurrentValue(Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty, properties.IsMono);
        TrackStereoButton.SetCurrentValue(Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty, properties.IsStereo);
        e.Handled = true;
    }

    /// <summary>Build package commands against the currently focused editor.</summary>
    private void PackageActionsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PackageEffectEditorViewModel package } button || !package.CanEdit) return;

        var menu = new ContextMenu();
        var add = new MenuItem { Header = "Add effect to package" };

        foreach (var kind in BuiltInEffects.Available)
            add.Items.Add(new MenuItem { Header = BuiltInEffects.Name(kind), Command = new UiCommand(() => package.AddEffect(kind)) });

        if (_vm is not null)
        {
            var plugins = new MenuItem { Header = "Plugins" };
            foreach (var plugin in _vm.Owner.Plugins.EnabledEffects)
                plugins.Items.Add(new MenuItem { Header = plugin.Description.Name, Command = new UiCommand(() => package.AddPlugin(plugin)) });
            add.Items.Add(new Separator());
            add.Items.Add(plugins);
        }

        menu.Items.Add(add);
        menu.Items.Add(new Separator());

        void Action(string name, PackageAction action, bool enabled = true) => menu.Items.Add(new MenuItem
        {
            Header = name,
            IsEnabled = enabled,
            Command = new UiCommand(() => package.Request(action))
        });

        Action("Reset to saved configuration…", PackageAction.Reset);
        Action("Save as new package…", PackageAction.SaveAsNew);
        Action("Update saved package…", PackageAction.UpdateSaved, package.HasLibraryEntry);
        menu.Items.Add(new Separator());
        Action("Ungroup effects", PackageAction.Ungroup);
        Action("Remove package", PackageAction.Remove);
        button.ContextMenu = menu;
        menu.Open(button);
        e.Handled = true;
    }

    private ClipInspectorViewModel? _vm;
    private ClipEffectEditorViewModel? _dragged;
    private ClipEffectEditorViewModel[] _chain = [];
    private AudioNest.Domain.EffectSpec[] _descriptions = [];
    private IPointer? _pointer;
    private Point _press;
    private Point _position;
    private bool _dragging;
    private int _destination;
    private Guid? _destinationPackage;
    private Border? _dropPackageBorder;
    private readonly DispatcherTimer _scrollTimer;

    /// <summary>Bind inspector changes and set up drag auto-scrolling.</summary>
    public ClipInspectorView()
    {
        InitializeComponent();
        Focusable = true;
        _scrollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => AutoScroll());
        _scrollTimer.Stop();
        DataContextChanged += (_, _) => Bind();
        AttachedToVisualTree += (_, _) => Bind();
        DetachedFromVisualTree += (_, _) => { CancelDrag(); Unbind(); };
    }

    /// <summary>Detach notifications when the inspector leaves its data context.</summary>
    private void Unbind()
    {
        if (_vm is not null) _vm.PropertyChanged -= OnInspectorChanged;
    }

    /// <summary>Cancel old gestures and subscribe to the new inspector.</summary>
    private void Bind()
    {
        CancelDrag();
        Unbind();
        _vm = DataContext as ClipInspectorViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnInspectorChanged;
    }

    private void OnInspectorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_dragged is not null && !ValidDrag()) CancelDrag();
    }
    
    /// <summary>Check that selection and effect identities still match the captured drag.</summary>
    private bool ValidDrag() => IsEffectivelyVisible && _dragged?.CanEdit == true && _vm is not null &&
        _vm.Effects.Count == _chain.Length && _vm.Effects.Where((editor, i) =>
            !ReferenceEquals(editor, _chain[i]) || !ReferenceEquals(editor.Description, _descriptions[i])).Any() == false;

    /// <summary>Capture an effect header for a possible reorder, excluding action buttons.</summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_vm is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Control source) return;
        var ancestors = source.GetVisualAncestors().Prepend(source).ToArray();
        // Arrow/remove controls own their clicks and must never start a drag.
        if (ancestors.OfType<Button>().Any()) return;
        var header = ancestors.OfType<Border>().FirstOrDefault(b => b.Classes.Contains("effectHeader"));
        if (header?.DataContext is not ClipEffectEditorViewModel { CanEdit: true } editor) return;
        CancelDrag();
        Focus();
        _dragged = editor;
        _chain = _vm.Effects.ToArray();
        _descriptions = _chain.Select(c => c.Description).ToArray();
        _press = _position = e.GetPosition(this);
        _destination = editor.Index;
        _destinationPackage = editor.ParentPackageId;
        _pointer = e.Pointer;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    /// <summary>Start a drag after the movement threshold and update its insertion guide.</summary>
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        if (_dragged is null || e.Pointer.Captured != this) return;
        if (!ValidDrag()) { CancelDrag(); return; }

        _position = e.GetPosition(this);

        if (!_dragging && (Math.Abs(_position.X - _press.X) > 4 || Math.Abs(_position.Y - _press.Y) > 4))
        {
            _dragging = true;
            _dragged.IsReordering = true;
            _scrollTimer.Start();
        }

        if (_dragging) UpdateDestination();
        e.Handled = true;
    }

    /// <summary>Resolve package membership and exact divider position for a drop.</summary>
    private void UpdateDestination()
    {
        // Hit-test package membership before insertion order. A package's gutter targets the root.
        ClearPackageHighlight();
        if (_dragged is null || _vm is null) return;

        var sections = EffectSections.GetVisualDescendants().OfType<StackPanel>()
            .Where(p => p.Classes.Contains("effectSection") && p.IsEffectivelyVisible && p.DataContext is ClipEffectEditorViewModel)
            .ToArray();
        var roots = sections.Where(p => Editor(p).ParentPackageId is null).OrderBy(p => Editor(p).Index).ToArray();

        _destinationPackage = null;
        var candidates = roots;
        PackageEffectEditorViewModel? destination = null;
        StackPanel? packageSection = null;

        if (!_dragged.IsPackage && Contains(_position))
        {
            foreach (var section in roots.Where(p => Editor(p) is PackageEffectEditorViewModel))
            {
                var package = (PackageEffectEditorViewModel)Editor(section);
                var container = Part(section, "effectContainer");
                var bounds = InView(container);
                var header = InView(Part(section, "effectHeader"));

                // The left gutter and header's top/bottom edges target the root
                // chain. Its middle and expanded interior target membership.
                var insideHeader = _position.Y >= header.Top + 8 && _position.Y < header.Bottom - 8;
                var insideBody = package.IsExpanded && _position.Y >= header.Bottom &&
                    _position.Y < bounds.Bottom - container.BorderThickness.Bottom;
                if (_position.X < bounds.Left + 24 || _position.X > bounds.Right ||
                    (!insideHeader && !insideBody)) continue;

                destination = package;
                packageSection = section;
                _destinationPackage = package.Package.InstanceId;
                _dropPackageBorder = container;
                _dropPackageBorder.Classes.Add("dropTarget");
                candidates = sections.Where(p => Editor(p).ParentPackageId == _destinationPackage)
                    .OrderBy(p => Editor(p).Index).ToArray();

                break;
            }
        }

        _destination = destination is { IsExpanded: false } ? destination.Effects.Count : candidates.Length;
        if (destination is not { IsExpanded: false })
            foreach (var section in candidates)
            {
                var header = InView(Part(section, "effectHeader"));
                if (_position.Y >= header.Center.Y) continue;
                _destination = Editor(section).Index;
                break;
            }

        var finalIndex = _destinationPackage == _dragged.ParentPackageId && _destination > _dragged.Index ? _destination - 1 : _destination;
        var changes = _destinationPackage != _dragged.ParentPackageId || finalIndex != _dragged.Index;

        // Each boundary is represented by an existing divider, not a header edge.
        // A collapsed package keeps its internals hidden, so use its outer end
        // divider plus the membership border highlight for an append.
        var divider = destination is { IsExpanded: false } ? Part(packageSection!, "effectEndDivider") :
            _destination > 0 ? Part(candidates[_destination - 1], "effectEndDivider") :
            destination is not null ? Part(packageSection!, "packageStartDivider") : RootEffectsDivider;

        var boundsInView = InView(divider);
        var viewport = new Rect(InspectorScroll.TranslatePoint(default, this)!.Value, InspectorScroll.Viewport);
        var visible = boundsInView.Intersect(viewport).Intersect(new Rect(Bounds.Size));

        EffectDropIndicator.IsVisible = changes && Contains(_position) && visible.Width > 0 && visible.Height > 0;
        if (!changes) ClearPackageHighlight();
        EffectDropIndicator.Margin = new Thickness(visible.X, visible.Y, 0, 0);
        EffectDropIndicator.Width = Math.Max(0, visible.Width);
        EffectDropIndicator.Height = Math.Max(0, visible.Height);
    }

    private static ClipEffectEditorViewModel Editor(Control section) => (ClipEffectEditorViewModel)section.DataContext!;
    private static Border Part(Control section, string part) => section.GetVisualDescendants().OfType<Border>()
        .First(b => b.Classes.Contains(part) && ReferenceEquals(b.DataContext, section.DataContext));
    private Rect InView(Control control) => new(control.TranslatePoint(default, this)!.Value, control.Bounds.Size);
    /// <summary>Remove the temporary border around a package drop target.</summary>
    private void ClearPackageHighlight()
    {
        _dropPackageBorder?.Classes.Remove("dropTarget");
        _dropPackageBorder = null;
    }
    private bool Contains(Point point) => InspectorScroll.Bounds.Contains(point);

    /// <summary>Scroll while dragging near an edge and recompute the destination.</summary>
    private void AutoScroll()
    {
        if (!_dragging || !ValidDrag()) { CancelDrag(); return; }
        if (!Contains(_position)) { EffectDropIndicator.IsVisible = false; ClearPackageHighlight(); return; }
        var delta = _position.Y < InspectorScroll.Bounds.Top + 28 ? -18 : _position.Y > InspectorScroll.Bounds.Bottom - 28 ? 18 : 0;

        if (delta != 0)
        {
            var maximum = Math.Max(0, InspectorScroll.Extent.Height - InspectorScroll.Viewport.Height);
            InspectorScroll.Offset = new Vector(0, Math.Clamp(InspectorScroll.Offset.Y + delta, 0, maximum));
        }

        UpdateDestination();
    }

    /// <summary>Finish a valid effect move only after clearing pointer capture and drag visuals.</summary>
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragged is null || e.InitialPressMouseButton != MouseButton.Left) return;
        _position = e.GetPosition(this);
        var editor = _dragged;
        var commit = _dragging && ValidDrag() && Contains(_position);
        if (commit) UpdateDestination();
        var destination = _destination;
        var packageId = _destinationPackage;

        // Clear capture/visual state before the edit notifies bindings and reconciles editor objects.
        CancelDrag();
        if (commit) editor.MoveToContainer(packageId, destination);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        CancelDrag();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && _dragged is not null) { CancelDrag(); e.Handled = true; }
    }
    
    /// <summary>Discard captured drag state without editing the effects chain.</summary>
    private void CancelDrag()
    {
        var pointer = _pointer;
        var editor = _dragged;
        _dragged = null;
        _pointer = null;
        _chain = [];
        _descriptions = [];
        _destinationPackage = null;
        ClearPackageHighlight();
        _dragging = false;
        _scrollTimer.Stop();
        EffectDropIndicator.IsVisible = false;
        if (editor is not null) editor.IsReordering = false;
        if (pointer?.Captured == this) pointer.Capture(null);
    }
}
