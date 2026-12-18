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
    private readonly IAudioEngine _engine;
    private readonly ProjectAudioSession _audioSession;
    private readonly DesktopAudio _audio;
    private readonly IProjectStore _store;
    private string? _projectPath;
    private string _status = "Ready. Import audio or record your first take.";
    private bool _disposed;
    private bool _waitingForAudio;
    private readonly string _workspace;
    private double _timelineViewportWidth = 600;
    private double _timelineViewportHeight = 300;
    private bool _isSnappingEnabled = true;
    private bool _isLeftShiftDown;
    private bool _isDarkMode = true;
    private float _outputPeak;
    private float _inputPeak;
    private ProjectClipboard? _clipboard;
    private readonly TimelineIndex _timeline = new();
    private readonly HashSet<Guid> _selected = [];
    private readonly Dictionary<Guid, double> _trackHeights = [];
    private TimelineTool _tool;
    private bool _trackFocused;

    /// <summary>Wire project, audio, plugin, package, and inspector services to the UI session.</summary>
    public MainViewModel(ProjectSession session, AudioLibrary library, AudioTransport transport,
        IAudioBackend backend, IProjectStore store, string? workspace = null, PluginRegistry? plugins = null,
        IPluginAudioRenderer? pluginRenderer = null, EffectPackageLibrary? packages = null, AudioDeviceSettingsStore? audioDevices = null)
        : this(session, DesktopAudio.Create(backend, workspace, plugins, pluginRenderer, library, transport),
            store, workspace, packages, audioDevices)
    { }

    public MainViewModel(ProjectSession session, DesktopAudio audio, IProjectStore store, string? workspace = null,
        EffectPackageLibrary? packages = null, AudioDeviceSettingsStore? audioDevices = null)
    {
        _session = session;
        _engine = audio.Engine;
        _audio = audio;
        _audioSession = new ProjectAudioSession(session, _engine);
        _store = store;

        var paths = workspace is null ? audio.Paths : new ApplicationPaths(workspace);
        _workspace = paths.Media;

        AudioDevices = audioDevices ?? new AudioDeviceSettingsStore(paths.Settings);
        _engine.Devices.SetOutput(AudioDevices.Current.Output?.Id, AudioDevices.Current.MonoOutput);
        if (AudioDevices.LoadError is { } deviceError) _status = deviceError;

        Plugins = audio.Plugins;
        Plugins.Changed += OnPluginsChanged;

        Packages = packages ?? new EffectPackageLibrary(paths.EffectPackages);
        Packages.Changed += OnPackagesChanged;

        Inspector = new ClipInspectorViewModel(this);
        SelectionTool = new UiCommand(() => SetTool(TimelineTool.Selection), () => CanEdit);
        RazorTool = new UiCommand(() => SetTool(TimelineTool.Razor), () => CanEdit);
        TrackSelectForwardTool = new UiCommand(() => SetTool(TimelineTool.TrackSelectForward), () => CanEdit);
        HandTool = new UiCommand(() => SetTool(TimelineTool.Hand), () => CanEdit);

        _audioSession.Changed += OnProjectChanged;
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
    internal AudioCache? Cache => _engine.Media.Storage.Cache;
    internal AudioDiagnostics Diagnostics => _engine.Diagnostics;
    public event Action<PackageEffectEditorViewModel, PackageAction>? PackageActionRequested;

    public ObservableCollection<TrackHeaderViewModel> TrackHeaders { get; } = [];
    public ClipInspectorViewModel Inspector { get; }
    public UiCommand SelectionTool { get; }
    public UiCommand RazorTool { get; }
    public UiCommand TrackSelectForwardTool { get; }
    public UiCommand HandTool { get; }

    // Focus is not the same as the remembered import/paste destination.
    public ImmutableArray<EffectSpec> FocusedEffects => IsTrackFocused ? SelectedTrack!.Effects : SelectedClip?.Effects ?? [];
    public TimelineTool Tool => _tool;
    public bool IsSelectionTool => Tool == TimelineTool.Selection;
    public bool IsRazorTool => Tool == TimelineTool.Razor;
    public bool IsTrackSelectForwardTool => Tool == TimelineTool.TrackSelectForward;
    public bool IsHandTool => Tool == TimelineTool.Hand;
    public bool CanPaste => CanEdit && _clipboard is not null && _clipboard.SampleRate == Project.SampleRate;
    public AudioProject Project => _session.Project;
    internal AudioProject DisplayProject => _pendingProject ?? Project;
    public AudioClip? SelectedClip => _timeline.Clip(SelectedClipId);
    public AudioTrack? SelectedTrack => _timeline.Track(SelectedTrackId);
    public Guid? SelectedClipId { get; private set; }
    public IReadOnlySet<Guid> SelectedClipIds => _selected;
    public bool IsClipSelected(Guid id) => _selected.Contains(id);
    public Guid? SelectedTrackId
    {
        get => _pendingProject is not null && SelectedClip is { } clip ? _timeline.Parent(clip.Id).Id : field;
        private set;
    }
    public bool IsTrackFocused => _trackFocused && SelectedTrack is not null && SelectedClip is null;
    public EffectTarget? FocusedTarget => SelectedClip is { } clip ? new(clip.Id) :
        IsTrackFocused && SelectedTrack is { } track ? new(track.Id, true) : null;
    public bool HasEffectTarget => CanEdit && FocusedTarget is not null;
    public long Position => _engine.Transport.Position;
    public bool IsDirty => _session.IsDirty;
    public bool IsBusy => _job is not null;
    public bool IsRecording => _engine.Recording.State.Status != RecordingStatus.Idle;
    public bool CanEdit => !_disposed && !IsBusy && !IsRecording;
    public bool CanUndo => CanEdit && _session.CanUndo;
    public bool CanRedo => CanEdit && _session.CanRedo;
    public bool CanPlay => CanEdit && _engine.State.CanPlay;
    public bool CanPause => CanStop && !IsRecording && _engine.Transport.IsPlaying;
    public bool CanStop => !_disposed && (!IsBusy || (_allowPlaybackStop && !IsRecording));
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
    public string Status => _job?.IsCancellationRequested == true ? "Cancelling…" :
        _progress?.Text ?? (!IsBusy && _waitingForAudio && _engine.Transport.IsPlaying ? "Waiting for audio…" : _status);
    public string SelectionStatus => SelectedClip is { } clip
        ? $"{(_selected.Count > 1 ? $"{_selected.Count} clips selected — " : "")}{_timeline.Parent(clip.Id).Name}  ·  {clip.Name}" : "";
    public string StatusBarText => IsBusy || SelectedClip is null ? Status :
        IsRecording || _waitingForAudio || Status == "Cancelled." || Status.StartsWith("Error:", StringComparison.Ordinal)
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
    public string PlayLabel => _engine.Transport.IsPlaying ? "Pause" : "Play";
    public string RecordLabel => IsRecording ? "Recording…" : "● Record";
    public string PositionText
    {
        get
        {
            var frame = Position;
            var whole = frame / Project.SampleRate;
            var micros = frame % Project.SampleRate * 1_000_000 / Project.SampleRate;
            return $"{whole / 3600:00}:{whole / 60 % 60:00}:{whole % 60:00}.{micros:000000}";
        }
    }

    public string PositionFramesText => $"Frame {Position:N0}";

    public double PixelsPerSecond { get; private set; } = 90;
    public RecordingSnapshot? LiveRecording { get; private set; }
    public Guid RecordingTrackId => _engine.Recording.State.Take?.TrackId ?? Guid.Empty;
    public long RecordingStart => _engine.Recording.State.Take?.Start ?? 0;
    public double TimelineWidth => Math.Max(_timelineViewportWidth, (Math.Max((double)DisplayProject.Duration / DisplayProject.SampleRate,
        (double)Math.Max(Position, LiveRecording is null ? 0 : RecordingStart + LiveRecording.Frames) / Project.SampleRate) + 5) * PixelsPerSecond);
    public double TrackContentHeight
    {
        get
        {
            double height = 0;
            foreach (var track in DisplayProject.Tracks) height += TrackHeight(track.Id);
            return height;
        }
    }
    public double TimelineHeight => Math.Max(_timelineViewportHeight, Math.Max(TimelineMetrics.TrackHeight, TrackContentHeight));
    public string? ProjectPath => _projectPath;
    private PcmFormat Format => Project.MixFormat();

    public AudioBuffer Buffer(Guid asset) => _engine.Media[asset, Format];

    public IWaveform Waveform(Guid asset) => _engine.Waveforms.GetWaveform(asset, DisplayProject.MixFormat());

    internal void DiscardPendingColumns() => _engine.Waveforms.DiscardPendingColumns();

    private static readonly PropertyChangedEventArgs AllChanged = new(null);

    /// <summary>Refresh bound UI state after a project or interaction change.</summary>
    private void Notify()
    {
        var transport = _engine.Transport.State;
        _shownPosition = transport.Position;
        _shownPlaying = transport.IsPlaying;
        _waitingForAudio = transport.WaitingForAudio;
        PropertyChanged?.Invoke(this, AllChanged);
        TimelineChanged?.Invoke();
        ClockChanged?.Invoke();
        foreach (var track in TrackHeaders) track.Refresh();
        Inspector.Refresh();
        SelectionTool.Refresh();
        RazorTool.Refresh();
        TrackSelectForwardTool.Refresh();
        HandTool.Refresh();
    }

    // Session changes arrive after validation. Reconcile selection before refreshing bound editors.
    private void OnProjectChanged(bool rateChanged)
    {
        _pendingProject = null;
        _timeline.Update(Project.Tracks);
        if (!ReferenceEquals(Project, _previewBase)) _previewBase = null;
        if (SelectedTrack is null)
        {
            _trackFocused = false;
            SelectedTrackId = Project.Tracks.FirstOrDefault()?.Id;
        }

        _selected.RemoveWhere(id => _timeline.Clip(id) is null);
        if (SelectedClip is null) SelectedClipId = _selected.Count == 0 ? null : _selected.First();
        if (SelectedClipId is { } selected) SelectedTrackId = _timeline.Parent(selected).Id;
        SyncTrackHeaders();

        if (rateChanged) _outputPeak = _inputPeak = 0;
        Notify();
    }

    /// <summary>Prepare first, then publish one undoable edit and its matching audio graph.</summary>
    public void Edit(string name, Func<AudioProject, AudioProject> edit, bool keepPlaying = false,
        Action? afterCommit = null)
    {
        if (!CanEdit) return;
        try
        {
            var next = edit(Project);
            _preview?.Cancel();
            if (next == Project && _previewBase is not null) RestoreMixPreview();
            if (next != Project && _audioSession.NeedsWorker(next))
            {
                // The preview must be safe to index and render before the session
                // performs its independent validation at commit.
                next.Validate();
                _ = CommitAsync();
                return;
            }
            _audioSession.Edit(name, _ => next, keepPlaying);
            _status = name;
            // OnProjectChanged already refreshed the project, selection and inspector.
            NotifyStatus();
            afterCommit?.Invoke();

            async Task CommitAsync()
            {
                await RunAsync($"{name}: preparing audio", async token =>
                {
                    await _audioSession.EditAsync(name, next, keepPlaying, token);
                    _status = name;
                }, allowPlaybackStop: keepPlaying, pending: next);
                if (ReferenceEquals(Project, next)) afterCommit?.Invoke();
                else if (_previewBase is not null) RestoreMixPreview();
            }
        }
        catch (Exception ex)
        {
            ReportError(ex);
            if (_previewBase is not null) RestoreMixPreview();
        }
    }

    /// <summary>Show an operation failure without replacing the current project.</summary>
    public void ReportError(Exception ex)
    {
        _status = $"Error: {ex.Message}";
        Notify();
    }

    internal AudioTrack HeaderTrack(Guid id) => _timeline.Track(id)
        ?? throw new InvalidOperationException("Track is no longer in this project.");

    /// <summary>Keep track header view models in project order without discarding survivors.</summary>
    private void SyncTrackHeaders()
    {
        // Keep surviving view models so focus and in-progress controls are not recreated.
        for (var i = TrackHeaders.Count - 1; i >= 0; i--)
            if (_timeline.Row(TrackHeaders[i].Id) < 0) TrackHeaders.RemoveAt(i);

        var tracks = DisplayProject.Tracks;
        for (var i = 0; i < tracks.Length; i++)
        {
            var track = tracks[i];
            if (i < TrackHeaders.Count && TrackHeaders[i].Id == track.Id) continue;

            // The prefix already matches. Appending a large project needs no search.
            var existing = i;
            while (existing < TrackHeaders.Count && TrackHeaders[existing].Id != track.Id) existing++;
            if (existing == TrackHeaders.Count) TrackHeaders.Insert(i, new TrackHeaderViewModel(this, track.Id));
            else TrackHeaders.Move(existing, i);
        }
    }

    /// <summary>Detach service events and release playback and recording resources.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _refreshPending = false;
        CancelOperation();
        _preview?.Cancel();
        _audioSession.Changed -= OnProjectChanged;
        _clipboard?.Dispose();
        _clipboard = null;
        _audioSession.Dispose();
        Plugins.Changed -= OnPluginsChanged;
        Packages.Changed -= OnPackagesChanged;
        _engine.Dispose();
    }
}
