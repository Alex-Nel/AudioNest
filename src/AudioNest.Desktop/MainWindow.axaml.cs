using Avalonia.Controls;
using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.Styling;

namespace AudioNest.Desktop;

// Window composition and event wiring. Timeline, input, dialogs and menus live in companion files.
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _timer;
    private bool _allowClose;
    private bool _confirmingClose;
    private bool _synchronizingScroll;
    // Align the default divider with the 300px meters plus 10px toolbar right padding.
    private double _inspectorWidth = 310;
    private double _meterWidth = 300;
    private double _trackHeaderWidth = TimelineMetrics.HeaderWidth;
    private bool _altZoomUsed;
    private bool _spacePressed;
    private static readonly FilePickerFileType ProjectType = new("AudioNest project") { Patterns = ["*.audionest"] };
    private static readonly FilePickerFileType AudioType = new("Audio files") { Patterns = ["*.wav", "*.mp3", "*.aac", "*.m4a", "*.ogg", "*.oga", "*.flac"] };

    /// <summary>Wire view-model state, menus, layout, timeline scrolling, and input handlers.</summary>
    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        BuildMenus();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == NativeMenu.IsNativeMenuExportedProperty) UpdateMenuExport();
        };
        _vm.PropertyChanged += OnViewModelChanged;
        _vm.PluginEditorRequested += OnPluginEditorRequested;
        _vm.PackageActionRequested += OnPackageActionRequested;
        _vm.ClipExportRequested += OnClipExportRequested;
        ApplyTheme();

        // Panel widths are view state; resizing never edits the project or its undo history.
        SizeChanged += (_, _) => UpdateResponsiveLayout();
        var moveInspector = new MenuItem { Header = "Move inspector to left" };
        moveInspector.Command = new UiCommand(() =>
        {
            var moveLeft = Grid.GetColumn(Inspector) == 2;
            Grid.SetColumn(Inspector, moveLeft ? 0 : 2);
            Grid.SetColumn(TimelineArea, moveLeft ? 2 : 0);
            moveInspector.Header = moveLeft ? "Move inspector to right" : "Move inspector to left";
            UpdateResponsiveLayout();
        });
        MainInspector.InspectorHeader.ContextMenu = new ContextMenu { Items = { moveInspector } };
        InspectorSplitter.DragCompleted += (_, _) => _inspectorWidth = EditorBody.ColumnDefinitions[Grid.GetColumn(Inspector)].ActualWidth;
        MeterSplitter.DragCompleted += (_, _) => _meterWidth = ToolbarGrid.ColumnDefinitions[4].ActualWidth;
        TrackHeadersWidthGrip.DragDelta += (_, e) => ResizeTrackHeaders(TimelineTracksRow.ColumnDefinitions[0].ActualWidth + e.Vector.X);
        TrackHeadersWidthGrip.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Left or Key.Right)) return;
            ResizeTrackHeaders(TimelineTracksRow.ColumnDefinitions[0].ActualWidth + (e.Key == Key.Left ? -10 : 10));
            e.Handled = true;
        };
        TimelineArea.SizeChanged += (_, _) => UpdateTrackHeaderLayout();

        // A row opens track actions; blank header space clears focus and offers track creation.
        TrackHeadersPanel.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(TrackHeadersPanel).Properties.IsLeftButtonPressed &&
                _vm.TrackIndexAt(e.GetPosition(TrackHeadersPanel).Y) < 0) _vm.ClearSelection();
        }, RoutingStrategies.Tunnel);

        TrackHeadersPanel.ContextRequested += (_, e) =>
        {
            TrackHeadersPanel.ContextMenu?.Close();
            TrackHeadersPanel.ContextMenu = null;
            e.Handled = true;

            if (!_vm.CanEdit || !e.TryGetPosition(TrackHeadersPanel, out var point)) return;
            var row = _vm.TrackIndexAt(point.Y);

            if (row >= 0)
            {
                var track = _vm.Project.Tracks[row];
                _vm.Select(track.Id, null);
                var menu = new ContextMenu();
                menu.Items.Add(new MenuItem { Header = "Rename track…", Command = new UiCommand(() => RunMenuAsync(() => RenameTrackAsync(track.Id))) });
                menu.Items.Add(new MenuItem
                {
                    Header = "Mute track",
                    Command = new UiCommand(() => _vm.ToggleTrackMute(track.Id)),
                    ToggleType = MenuItemToggleType.CheckBox,
                    IsChecked = track.Muted
                });
                menu.Items.Add(new Separator());
                menu.Items.Add(new MenuItem { Header = "Delete track", Command = new UiCommand(() => _vm.DeleteTrack(track.Id)) });
                TrackHeadersPanel.ContextMenu = menu;
            }
            else
            {
                _vm.ClearSelection();
                TrackHeadersPanel.ContextMenu = TimelineContextMenus.TrackCreation(_vm);
            }
            TrackHeadersPanel.ContextMenu.Open(TrackHeadersPanel);
        };

        // Ruler and waveform share horizontal time; tracks and headers share vertical scrolling.
        TimelineArea.AddHandler(PointerWheelChangedEvent, OnTimelineWheel, RoutingStrategies.Tunnel);
        ClipViewport.AddHandler(PointerPressedEvent, StartHandDrag, RoutingStrategies.Tunnel);
        ClipViewport.AddHandler(PointerMovedEvent, MoveHandDrag, RoutingStrategies.Tunnel);
        ClipViewport.AddHandler(PointerReleasedEvent, EndHandDrag, RoutingStrategies.Tunnel);
        ClipViewport.PointerCaptureLost += (_, _) => _handDrag = null;
        TimelineScroll.ScrollChanged += (_, _) => SynchronizeTimeline();

        RulerScroll.ScrollChanged += (_, _) =>
        {
            if (!_synchronizingScroll) TimelineScroll.Offset = new Vector(RulerScroll.Offset.X, 0);
        };

        TimelineScroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ViewportProperty || e.Property == ScrollViewer.ExtentProperty) SynchronizeTimeline();
            if (e.Property == ScrollViewer.OffsetProperty) _vm.SetTimelineOffset(TimelineScroll.Offset.X);
        };

        TracksVerticalScroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ViewportProperty)
                _vm.SetTimelineViewportHeight(TracksVerticalScroll.Viewport.Height);
        };

        TimelineHorizontalBar.PropertyChanged += (_, e) =>
        {
            if (e.Property == Avalonia.Controls.Primitives.RangeBase.ValueProperty && !_synchronizingScroll)
                TimelineScroll.Offset = new Vector(TimelineHorizontalBar.Value, 0);
        };

        Opened += (_, _) =>
        {
            UpdateResponsiveLayout();
            SynchronizeTimeline();
            UpdateMenuExport();
        };

        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Background, (_, _) => vm.Tick());
        _timer.Start();
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel, true);

        Deactivated += (_, _) =>
        {
            _vm.IsLeftAltDown = _vm.IsLeftShiftDown = false;
            _altZoomUsed = _spacePressed = false;
        };

        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _timer.Stop();
            _vm.PropertyChanged -= OnViewModelChanged;
            _vm.PluginEditorRequested -= OnPluginEditorRequested;
            _vm.PackageActionRequested -= OnPackageActionRequested;
            _vm.ClipExportRequested -= OnClipExportRequested;
        };
    }

    /// <summary>Open a plugin editor and apply captured state only to its original effect.</summary>
    private void OnPluginEditorRequested(PluginEffectEditorViewModel editor) => RunMenuAsync(async () =>
    {
        if (!editor.CanOpen || _vm.Plugins.Find(editor.Plugin) is not { } registration) return;
        var expected = editor.Description;
        using var session = new AudioNest.Plugins.PluginSession(registration, editor.Plugin);
        using var dialog = new PluginEditorWindow(session, _vm.Project.SampleRate);
        if (await dialog.ShowDialog<string?>(this) is { } state) editor.ApplyState(expected, state);
    });

    /// <summary>Refresh global theme and menus on a full view-model notification.</summary>
    private void OnViewModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not null) return;
        ApplyTheme();
        RefreshMenus();
    }

    /// <summary>Sync the application theme with the editor preference.</summary>
    private void ApplyTheme()
    {
        var theme = _vm.IsDarkMode ? ThemeVariant.Dark : ThemeVariant.Light;
        if (Avalonia.Application.Current is { } app && app.RequestedThemeVariant != theme)
            app.RequestedThemeVariant = theme;
    }

    // XAML event handlers intentionally stay thin: behavior belongs to the view model.
    private async void ImportClick(object? sender, RoutedEventArgs e) => await ImportAudioAsync();
    private void PlayClick(object? sender, RoutedEventArgs e) => _vm.StartPlayback();
    private void PauseClick(object? sender, RoutedEventArgs e) => _vm.Pause();
    private void SkipBackClick(object? sender, RoutedEventArgs e) => _vm.SkipToStart();
    private void SkipForwardClick(object? sender, RoutedEventArgs e) => _vm.SkipToEnd();
    private async void StopClick(object? sender, RoutedEventArgs e) => await _vm.StopAsync();
    private void RecordClick(object? sender, RoutedEventArgs e) => _vm.Record();
    private void ZoomInClick(object? sender, RoutedEventArgs e) => ZoomAroundPlayhead(1.4);
    private void ZoomOutClick(object? sender, RoutedEventArgs e) => ZoomAroundPlayhead(1 / 1.4);
    private void FitClick(object? sender, RoutedEventArgs e)
    {
        _vm.FitProject();
        TimelineScroll.Offset = default;
    }
}
