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
    private readonly Func<IAudioEngine> _createDraft;
    private readonly IProjectStore _store;
    private string? _projectPath;
    private string _status = "Ready. Import audio or record your first take.";
    private JobProgress? _progress;
    private CancellationTokenSource? _job;
    private CancellationTokenSource? _preview;
    private bool _refreshPending;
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
        _createDraft = audio.CreateDraft;
        _audioSession = new ProjectAudioSession(session, _engine);
        _store = store;
        _workspace = workspace ?? DesktopAudio.DefaultWorkspace;
        AudioDevices = audioDevices ?? new AudioDeviceSettingsStore(Path.Combine(Path.GetDirectoryName(_workspace)!, "Settings"));
        _engine.Devices.SetOutput(AudioDevices.Current.Output?.Id, AudioDevices.Current.MonoOutput);
        if (AudioDevices.LoadError is { } deviceError) _status = deviceError;
        Plugins = audio.Plugins;
        Plugins.Changed += OnPluginsChanged;

        Packages = packages ?? new EffectPackageLibrary(Path.Combine(Path.GetDirectoryName(_workspace)!, "EffectPackages"));
        Packages.Changed += OnPackagesChanged;
        Inspector = new ClipInspectorViewModel(this);
        SelectionTool = new UiCommand(() => SetTool(TimelineTool.Selection), () => CanEdit);
        RazorTool = new UiCommand(() => SetTool(TimelineTool.Razor), () => CanEdit);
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
    public long Position => _engine.Transport.Position;
    public bool IsDirty => _session.IsDirty;
    public bool IsBusy { get; private set; }
    public bool IsRecording => _engine.Recording.State.Status != RecordingStatus.Idle;
    public bool CanEdit => !IsBusy && !IsRecording;
    public bool CanUndo => CanEdit && _session.CanUndo;
    public bool CanRedo => CanEdit && _session.CanRedo;
    public bool CanPlay => !IsBusy && _engine.State.CanPlay;
    public bool CanPause => CanEdit && _engine.Transport.IsPlaying;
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
    public string Status => _progress?.Text ?? (_waitingForAudio && _engine.Transport.IsPlaying ? "Waiting for audio…" : _status);
    public string SelectionStatus => SelectedClip is { } clip
        ? $"{(_selected.Count > 1 ? $"{_selected.Count} clips selected — " : "")}{ProjectEdits.FindTrack(Project, clip.Id).Name}  ·  {clip.Name}" : "";
    public string StatusBarText => SelectedClip is null ? Status :
        IsBusy || IsRecording || _waitingForAudio || Status.StartsWith("Error:", StringComparison.Ordinal)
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
            var whole = Position / Project.SampleRate;
            var micros = Position % Project.SampleRate * 1_000_000 / Project.SampleRate;
            return $"{whole / 3600:00}:{whole / 60 % 60:00}:{whole % 60:00}.{micros:000000}";
        }
    }

    public string PositionFramesText => $"Frame {Position:N0}";

    public double PixelsPerSecond { get; private set; } = 90;
    public RecordingSnapshot? LiveRecording { get; private set; }
    public Guid RecordingTrackId => _engine.Recording.State.Take?.TrackId ?? Guid.Empty;
    public long RecordingStart => _engine.Recording.State.Take?.Start ?? 0;
    public double TimelineWidth => Math.Max(_timelineViewportWidth, ((double)Math.Max(Math.Max(Project.Duration, Position),
        LiveRecording is null ? 0 : RecordingStart + LiveRecording.Frames) / Project.SampleRate + 5) * PixelsPerSecond);
    public double TrackContentHeight => Project.Tracks.Sum(t => TrackHeight(t.Id));
    public double TimelineHeight => Math.Max(_timelineViewportHeight, Math.Max(TimelineMetrics.TrackHeight, TrackContentHeight));
    public AudioBuffer Buffer(Guid asset) => _engine.Media[asset, Format];
    public IWaveform Waveform(Guid asset) => _engine.Waveforms.GetWaveform(asset, Format);
    internal void DiscardPendingColumns() => _engine.Waveforms.DiscardPendingColumns();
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
    private void OnProjectChanged(bool rateChanged)
    {
        if (!ReferenceEquals(Project, _previewBase)) _previewBase = null;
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
                _ = CommitAsync();
                return;
            }
            _audioSession.Edit(name, _ => next, keepPlaying);
            _status = name;
            Notify();
            afterCommit?.Invoke();

            async Task CommitAsync()
            {
                await RunAsync(async token =>
                {
                    await _audioSession.EditAsync(name, next, keepPlaying, token);
                    _status = name;
                });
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

    // Busy state is shared by disk/decoder operations; their continuations publish on the UI thread.
    // Poll only the latest value: a long export must not enqueue thousands of dispatcher callbacks.
    private sealed class JobProgress(string operation) : IProgress<double>, IProgress<long>
    {
        private int _percent;
        private long _frames;
        public string? Text { get; private set; }
        public void Report(double value) => Volatile.Write(ref _percent, (int)(value * 100));
        public void Report(long value) => Interlocked.Exchange(ref _frames, value);
        public void Refresh()
        {
            var frames = Interlocked.Read(ref _frames);
            var amount = frames > 0 ? $"{frames:N0} frames" : $"{Volatile.Read(ref _percent)}%";
            Text = $"{operation}… {amount} (Esc to cancel)";
        }
    }

    public void CancelOperation() => _job?.Cancel();

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        _preview?.Cancel();
        using var job = new CancellationTokenSource();
        _job = job;
        IsBusy = true;
        _status = "Working… (Esc to cancel)";
        Notify();
        try { await action(job.Token); }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { _status = "Cancelled."; }
        catch (Exception ex) { _status = $"Error: {ex.Message}"; }
        finally
        {
            _job = null;
            _progress = null;
            IsBusy = false;
            Notify();
            if (_refreshPending) OnPluginsChanged();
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
            if (i < TrackHeaders.Count && TrackHeaders[i].Id == track.Id) continue;
            var existing = TrackHeaders.FirstOrDefault(t => t.Id == track.Id);
            if (existing is null) TrackHeaders.Insert(i, new TrackHeaderViewModel(this, track.Id));
            else TrackHeaders.Move(TrackHeaders.IndexOf(existing), i);
        }
    }

    /// <summary>Detach service events and release playback and recording resources.</summary>
    public void Dispose()
    {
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
