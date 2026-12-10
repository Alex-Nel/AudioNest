using System.Collections.Immutable;
using System.ComponentModel;
using System.Collections.ObjectModel;
using AudioNest.Application;
using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Plugins;
using AudioNest.Persistence;

namespace AudioNest.Desktop;

/// <summary>
/// UI-thread coordinator for the project, prepared audio and editor state.
/// The companion files group timeline, mixing, effects, playback and file operations.
/// All project mutations still pass through Edit or the staged file/history paths.
/// </summary>
public sealed partial class MainViewModel : INotifyPropertyChanged, IDisposable
{
    // Services own metadata/history, decoded media and the playing graph separately.
    private readonly ProjectSession _session;
    private readonly AudioLibrary _library;
    private readonly AudioTransport _transport;
    private readonly IAudioBackend _backend;
    private readonly IProjectStore _store;
    private IAudioRecording? _recording;
    private string? _recordingPath;
    private Guid _recordingTrack;
    private long _recordingStart;
    private string? _projectPath;
    private string _status = "Ready. Import audio or record your first take.";
    private readonly string _workspace;
    private double _timelineViewportWidth = 600;
    private double _timelineViewportHeight = 300;
    private bool _isSnappingEnabled = true;
    private bool _isLeftShiftDown;
    private bool _isDarkMode = true;
    private float _outputPeak;
    private float _inputPeak;
    private ClipClipboardGroup? _clipboard;
    private readonly Dictionary<Guid, AudioBuffer> _clipboardBuffers = [];
    private readonly HashSet<Guid> _selected = [];
    private readonly Dictionary<Guid, double> _trackHeights = [];
    private TimelineTool _tool;
    private bool _keepPlayingEdit;
    private bool _trackFocused;
    private RenderPlan? _preparedPlan;
    private RenderPlan? _pendingEditPlan;
    private int _clockRate = 48000;
    private readonly PluginRenderCache _pluginAudio;
    private string _pluginAvailability = "";
    private bool _pluginPreparationFailed;

    /// <summary>Wire project, audio, plugin, package, and inspector services to the UI session.</summary>
    public MainViewModel(ProjectSession session, AudioLibrary library, AudioTransport transport,
        IAudioBackend backend, IProjectStore store, string? workspace = null, PluginRegistry? plugins = null,
        IPluginAudioRenderer? pluginRenderer = null, EffectPackageLibrary? packages = null, AudioDeviceSettingsStore? audioDevices = null)
    {
        _session = session;
        _library = library;
        _transport = transport;
        _backend = backend;
        _store = store;
        _workspace = workspace ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioNest", "Media");
        AudioDevices = audioDevices ?? new AudioDeviceSettingsStore(Path.Combine(Path.GetDirectoryName(_workspace)!, "Settings"));
        _transport.SetOutputDevice(AudioDevices.Current.Output?.Id);
        if (AudioDevices.LoadError is { } deviceError) _status = deviceError;
        Plugins = plugins ?? new PluginRegistry(Path.Combine(Path.GetDirectoryName(_workspace)!, "Plugins"));
        _pluginAudio = new PluginRenderCache(pluginRenderer ?? new PluginAudioRenderer(Plugins));
        Plugins.Changed += OnPluginsChanged;

        Packages = packages ?? new EffectPackageLibrary(Path.Combine(Path.GetDirectoryName(_workspace)!, "EffectPackages"));
        Packages.Changed += OnPackagesChanged;
        Inspector = new ClipInspectorViewModel(this);
        SelectionTool = new UiCommand(() => SetTool(TimelineTool.Selection), () => CanEdit);
        RazorTool = new UiCommand(() => SetTool(TimelineTool.Razor), () => CanEdit);
        _session.Changed += OnProjectChanged;
        _session.Open(ProjectEdits.AddTrack(new AudioProject()));
    }

    // Views subscribe to the narrow clock/timeline events to avoid redrawing everything per tick.
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? TimelineChanged;
    public event Action? ClockChanged;
    public event Action<PluginEffectEditorViewModel>? PluginEditorRequested;
    public event Action<Guid>? ClipExportRequested;
    public PluginRegistry Plugins { get; }
    public EffectPackageLibrary Packages { get; }
    public AudioDeviceSettingsStore AudioDevices { get; }
    public event Action<PackageEffectEditorViewModel, PackageAction>? PackageActionRequested;

    public ObservableCollection<TrackHeaderViewModel> TrackHeaders { get; } = [];
    public ClipInspectorViewModel Inspector { get; }
    public UiCommand SelectionTool { get; }
    public UiCommand RazorTool { get; }

    // Focus is not the same as the remembered import/paste destination.
    public ImmutableArray<EffectSpec> FocusedEffects => IsTrackFocused ? SelectedTrack!.Effects : SelectedClip?.Effects ?? [];
    public TimelineTool Tool => _tool;
    public bool IsSelectionTool => Tool == TimelineTool.Selection;
    public bool IsRazorTool => Tool == TimelineTool.Razor;
    public bool CanPaste => CanEdit && _clipboard is not null && _clipboard.SampleRate == Project.SampleRate;
    public AudioProject Project => _session.Project;
    public AudioClip? SelectedClip => Project.Tracks.SelectMany(t => t.Clips).FirstOrDefault(c => c.Id == SelectedClipId);
    public AudioTrack? SelectedTrack => Project.Tracks.FirstOrDefault(t => t.Id == SelectedTrackId);
    public Guid? SelectedClipId { get; private set; }
    public IReadOnlySet<Guid> SelectedClipIds => _selected;
    public bool IsClipSelected(Guid id) => _selected.Contains(id);
    public Guid? SelectedTrackId { get; private set; }
    public bool IsTrackFocused => _trackFocused && SelectedTrack is not null && SelectedClip is null;
    public EffectTarget? FocusedTarget => SelectedClip is { } clip ? new(clip.Id) :
        IsTrackFocused && SelectedTrack is { } track ? new(track.Id, true) : null;
    public bool HasEffectTarget => CanEdit && FocusedTarget is not null;
    public long Position => _transport.Position;
    public bool IsDirty => _session.IsDirty;
    public bool IsBusy { get; private set; }
    public bool IsRecording => _recording is not null;
    public bool CanEdit => !IsBusy && !IsRecording;
    public bool CanUndo => CanEdit && _session.CanUndo;
    public bool CanRedo => CanEdit && _session.CanRedo;
    public bool CanPlay => CanEdit && !_transport.IsPlaying && !_pluginPreparationFailed && Project.Duration > 0;
    public bool CanPause => CanEdit && _transport.IsPlaying;
    public bool HasSelectedClip => CanEdit && SelectedClip is not null;
    public bool HasSelectedTrack => CanEdit && SelectedTrack is not null && FocusedTarget is not null;

    public bool IsSnappingEnabled
    {
        get => _isSnappingEnabled;
        set
        {
            if (_isSnappingEnabled != value)
            {
                _isSnappingEnabled = value;
                Notify();
            }
        }
    }

    public bool IsDarkMode
    {
        get => _isDarkMode;
        set
        {
            if (_isDarkMode != value)
            {
                _isDarkMode = value;
                Notify();
            }
        }
    }

    public string Title => $"{Project.Name}{(IsDirty ? " •" : "")} — AudioNest";
    public string Status => _status;
    public string SelectionStatus => SelectedClip is { } clip
        ? $"{(_selected.Count > 1 ? $"{_selected.Count} clips selected — " : "")}{ProjectEdits.FindTrack(Project, clip.Id).Name}  ·  {clip.Name}" : "";
    public string StatusBarText => SelectedClip is null ? Status :
        IsBusy || IsRecording || Status.StartsWith("Error:", StringComparison.Ordinal)
            ? $"{SelectionStatus} — {Status}" : SelectionStatus;

    public bool IsLeftAltDown { get; set; }
    public bool IsLeftShiftDown
    {
        get => _isLeftShiftDown;
        set
        {
            if (_isLeftShiftDown == value) return;
            _isLeftShiftDown = value;
            // Re-evaluate a captured clip's preview even without pointer movement.
            TimelineChanged?.Invoke();
        }
    }

    private bool SnapClips => IsSnappingEnabled != IsLeftShiftDown;
    private long SnapTolerance => (long)(TimelineMetrics.SnapPixels / PixelsPerSecond * Project.SampleRate);

    public double OutputLevel => MeterLevel(_outputPeak);
    public double InputLevel => MeterLevel(_inputPeak);
    public string OutputMeterText => $"Timeline output: {Decibels(_outputPeak)}";
    public string InputMeterText => IsRecording ? $"Microphone: {Decibels(_inputPeak)}" : "Microphone inactive";
    public string OutputDecibels => Decibels(_outputPeak);
    public string InputDecibels => IsRecording ? Decibels(_inputPeak) : "idle";
    public string PlayLabel => _transport.IsPlaying ? "Pause" : "Play";
    public string RecordLabel => IsRecording ? "Recording…" : "● Record";
    public string PositionText
    {
        get
        {
            var whole = Position / Project.SampleRate;
            var micros = Position % Project.SampleRate * 1_000_000 / Project.SampleRate;
            return $"{whole / 3600:00}:{whole / 60 % 60:00}:{whole % 60:00}.{micros:000000}";
        }
    }

    public string PositionFramesText => $"Frame {Position:N0}";
    public string ProjectInfo => $"{Project.Tracks.Length} tracks  /  {Project.SampleRate:N0} Hz  /  Stereo";
    public string SelectionText => SelectedClip is { } c
        ? $"{c.Name}\nStart: {(double)c.Start / Project.SampleRate:0.000} s\nLength: {(double)c.Length / Project.SampleRate:0.000} s\nSource in: {(double)c.SourceOffset / Project.SampleRate:0.000} s"
        : "Select a clip to edit it.\nDrag to move between tracks.";
    public string TrackText => SelectedTrack is { } t
        ? $"{t.Name}{(t.Muted ? " · muted" : "")}{(t.Solo ? " · solo" : "")}" : "No track selected";

    public double PixelsPerSecond { get; private set; } = 90;
    public RecordingSnapshot? LiveRecording { get; private set; }
    public Guid RecordingTrackId => _recordingTrack;
    public long RecordingStart => _recordingStart;
    public double TimelineWidth => Math.Max(_timelineViewportWidth, ((double)Math.Max(Math.Max(Project.Duration, Position),
        LiveRecording is null ? 0 : RecordingStart + LiveRecording.Frames) / Project.SampleRate + 5) * PixelsPerSecond);
    public double TrackContentHeight => Project.Tracks.Sum(t => TrackHeight(t.Id));
    public double TimelineHeight => Math.Max(_timelineViewportHeight, Math.Max(TimelineMetrics.TrackHeight, TrackContentHeight));
    public AudioBuffer Buffer(Guid asset) => _library[asset, Format];
    private PcmFormat Format => new(Project.SampleRate, 2);
    public string? ProjectPath => _projectPath;

    /// <summary>Refresh bound UI state after a project or interaction change.</summary>
    private void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        TimelineChanged?.Invoke();
        ClockChanged?.Invoke();
        foreach (var track in TrackHeaders) track.Refresh();
        Inspector.Refresh();
        SelectionTool.Refresh();
        RazorTool.Refresh();
    }

    // Session changes arrive after validation. Reconcile selection before refreshing bound editors.
    private void OnProjectChanged()
    {
        // Convert the cursor to the new clock before replacing the output graph.
        var rateChanged = _clockRate != Project.SampleRate;
        var cursor = rateChanged ? ProjectSampleRate.Cursor(Position, _clockRate, Project.SampleRate) : Position;

        if (SelectedTrack is null)
        {
            _trackFocused = false;
            SelectedTrackId = Project.Tracks.FirstOrDefault()?.Id;
        }

        var valid = Project.Tracks.SelectMany(t => t.Clips).Select(c => c.Id).ToHashSet();
        _selected.RemoveWhere(id => !valid.Contains(id));
        if (SelectedClip is null) SelectedClipId = _selected.Cast<Guid?>().FirstOrDefault();
        if (SelectedClipId is { } selected) SelectedTrackId = ProjectEdits.FindTrack(Project, selected).Id;
        SyncTrackHeaders();

        var plan = _pendingEditPlan ?? PreparePlan(Project);
        _pluginPreparationFailed = false;
        if (_keepPlayingEdit) _transport.UpdatePlan(plan);
        else _transport.SetPlan(plan);
        if (rateChanged)
        {
            _transport.Seek(cursor);
            _outputPeak = _inputPeak = 0;
            _clockRate = Project.SampleRate;
        }
        Notify();
    }

    /// <summary>Prepare first, then publish one undoable edit and its matching audio graph.</summary>
    public void Edit(string name, Func<AudioProject, AudioProject> edit, bool keepPlaying = false)
    {
        if (!CanEdit) return;
        try
        {
            if (!keepPlaying) _transport.Pause();
            _keepPlayingEdit = keepPlaying;

            var next = edit(Project);
            if (next != Project)
            {
                next.Validate();
                // Analysis/processor preparation can fail. Do it before history
                // publication so the project and playing graph remain in sync.
                _pendingEditPlan = PreparePlan(next);
                _session.Apply(name, _ => next);
            }
            _status = name;
            Notify();
        }
        catch (Exception ex) { ReportError(ex); }
        finally
        {
            _keepPlayingEdit = false;
            _pendingEditPlan = null;
        }
    }

    // Busy state is shared by disk/decoder operations; their continuations publish on the UI thread.
    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        _status = "Working…";
        Notify();
        try { await action(); }
        catch (Exception ex) { ReportError(ex); }
        finally
        {
            IsBusy = false;
            Notify();
        }
    }

    /// <summary>Show an operation failure without replacing the current project.</summary>
    public void ReportError(Exception ex)
    {
        _status = $"Error: {ex.Message}";
        Notify();
    }

    /// <summary>Keep track header view models in project order without discarding survivors.</summary>
    private void SyncTrackHeaders()
    {
        // Keep surviving view models so focus and in-progress controls are not recreated.
        for (var i = TrackHeaders.Count - 1; i >= 0; i--)
            if (!Project.Tracks.Any(t => t.Id == TrackHeaders[i].Id)) TrackHeaders.RemoveAt(i);

        for (var i = 0; i < Project.Tracks.Length; i++)
        {
            var track = Project.Tracks[i];
            var existing = TrackHeaders.FirstOrDefault(t => t.Id == track.Id);
            if (existing is null) TrackHeaders.Insert(i, new TrackHeaderViewModel(this, track.Id));
            else if (TrackHeaders.IndexOf(existing) != i) TrackHeaders.Move(TrackHeaders.IndexOf(existing), i);
        }
    }

    /// <summary>Detach service events and release playback and recording resources.</summary>
    public void Dispose()
    {
        _session.Changed -= OnProjectChanged;
        Plugins.Changed -= OnPluginsChanged;
        Packages.Changed -= OnPackagesChanged;
        _pluginAudio.Clear();
        _recording?.Dispose();
        _recording = null;
        _transport.Dispose();
    }
}
