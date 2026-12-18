using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>Previews and exports consume existing checkpoints. Reprocessing starts from decoded media.</summary>
public enum AudioPreparation { Edit, Transient, Reprocess }

public readonly record struct AudioEngineState(TransportState Transport, RecordingState Recording, Exception? PreparationError)
{
    public bool CanPlay => !Transport.IsPlaying && Transport.Duration > 0 &&
        Recording.Status == RecordingStatus.Idle && PreparationError is null;
}

// Control-thread policy shared by commands, including previously obtained service references.
internal sealed class EngineLifetime
{
    public bool Disposed { get; set; }
    public RecordingState Recording { get; set; }
    public Exception? PreparationError { get; set; }

    public void EnsureOpen() => ObjectDisposedException.ThrowIf(Disposed, typeof(AudioEngine));

    public void EnsureIdle()
    {
        EnsureOpen();
        if (Recording.Status != RecordingStatus.Idle)
            throw new InvalidOperationException("Finish recording before changing playback or the project.");
    }

    public void EnsurePlayable()
    {
        EnsureIdle();
        if (PreparationError is not null)
            throw new InvalidOperationException("Refresh the audio graph before playing.", PreparationError);
    }
}

/// <summary>Session-scoped control surface. Implementations are independent of UI and project history.</summary>
public interface IAudioEngine : IDisposable
{
    AudioDiagnostics Diagnostics { get; }
    IAudioTransport Transport { get; }
    IRecordingService Recording { get; }
    IAudioLibrary Media { get; }
    IWaveformProvider Waveforms { get; }
    IAudioDeviceService Devices { get; }
    IAudioExportService Export { get; }
    AudioEngineState State { get; }
    bool NeedsWorker(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null);
    RenderPlan Prepare(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null);
    Task<RenderPlan> PrepareAsync(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null,
        CancellationToken cancellationToken = default, AudioPreparation mode = AudioPreparation.Edit);
    /// <summary>Publish a fresh plan. Only stopped replacements can set the cursor.
    /// On failure the prior plan and cursor remain installed.</summary>
    void Publish(RenderPlan plan, bool live, long? position = null);
    void Preview(AudioProject project);
    void RefreshPlugins(AudioProject project);
    Task RefreshPluginsAsync(AudioProject project, CancellationToken cancellationToken);
}

/// <summary>Owns one playback graph and capture session. The host owns the shared hardware backend.</summary>
public sealed class AudioEngine : IAudioEngine
{
    private readonly AudioTransport _transport;
    private readonly RecordingService _recording;
    private readonly IPluginPlanBuilder? _plugins;
    private readonly PlanPreparation _preparation;
    private readonly EngineLifetime _lifetime;
    private bool _disposed;

    public AudioEngine(IAudioBackend backend, IPluginPlanBuilder? plugins = null,
        IAudioLibrary? library = null, AudioTransport? transport = null)
    {
        _plugins = plugins;
        _transport = transport ?? new AudioTransport(backend);
        _lifetime = _transport.Lifetime;
        _lifetime.EnsureOpen();
        _recording = new RecordingService(backend, _transport, _lifetime);
        Media = library ?? new AudioLibrary(backend);
        _preparation = new PlanPreparation(Media, plugins);
        Devices = new AudioDeviceService(backend, _transport);
        Diagnostics = new(_transport, _recording, Media.Storage);
        Export = new AudioExportService(backend, (project, token) =>
            PrepareAsync(project, cancellationToken: token, mode: AudioPreparation.Transient), Diagnostics);
    }

    public AudioDiagnostics Diagnostics { get; }
    public IAudioTransport Transport => _transport;
    public IRecordingService Recording => _recording;
    public IAudioLibrary Media { get; }
    public IWaveformProvider Waveforms => Media;
    public IAudioDeviceService Devices { get; }
    public IAudioExportService Export { get; }
    public AudioEngineState State => new(Transport.State, Recording.State, _lifetime.PreparationError);

    public bool NeedsWorker(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null)
    {
        _lifetime.EnsureOpen();
        return _preparation.NeedsWorker(project, _transport.CurrentPlan, staged);
    }

    // Interactive edits need immediate success/failure before the UI commits their metadata.
    public RenderPlan Prepare(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null)
        => Build(project, staged, AudioPreparation.Edit);

    private RenderPlan Build(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged, AudioPreparation mode)
    {
        _lifetime.EnsureIdle();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var plan = _preparation.Build(project, _transport.CurrentPlan, staged, mode);
        Diagnostics.PlanBuilt(start);
        return plan;
    }

    /// <summary>Build a detached plan without changing playback or the library index.</summary>
    public async Task<RenderPlan> PrepareAsync(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null,
        CancellationToken cancellationToken = default, AudioPreparation mode = AudioPreparation.Edit)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _lifetime.EnsureIdle();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var plan = await _preparation.BuildAsync(project, _transport.CurrentPlan, staged, cancellationToken, mode);
        plan.ResetOnHandoff = mode == AudioPreparation.Reprocess;
        Diagnostics.PlanBuilt(start);
        return plan;
    }

    public void Publish(RenderPlan plan, bool live, long? position = null)
    {
        _lifetime.EnsureIdle();
        if (live && position.HasValue) throw new ArgumentException("Live updates cannot move the cursor.", nameof(position));
        if (live) _transport.UpdatePlan(plan);
        else _transport.SetPlan(plan, position);
        _lifetime.PreparationError = null;
    }

    public void Preview(AudioProject project) => ReplaceLive(Build(project, null, AudioPreparation.Transient));

    private void ReplaceLive(RenderPlan plan)
    {
        try { Publish(plan, live: true); }
        catch { plan.Dispose(); throw; }
    }

    public void RefreshPlugins(AudioProject project)
    {
        _lifetime.EnsureIdle();
        try { ReplaceLive(Prepare(project)); }
        catch (Exception error)
        {
            _lifetime.PreparationError = error;
            _transport.Pause();
            throw;
        }
    }

    public async Task RefreshPluginsAsync(AudioProject project, CancellationToken cancellationToken)
    {
        _lifetime.EnsureIdle();
        var original = _transport.CurrentPlan;
        try
        {
            var plan = await PrepareAsync(project, cancellationToken: cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_transport.CurrentPlan != original) { plan.Dispose(); return; }
                Publish(plan, live: true);
            }
            catch { plan.Dispose(); throw; }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only the detached candidate was abandoned. Preserve the installed
            // graph, cursor and any prior error until a refresh actually succeeds.
            throw;
        }
        catch (Exception error)
        {
            if (!_disposed && _transport.CurrentPlan == original)
            {
                _lifetime.PreparationError = error;
                _transport.Pause();
            }
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Disposed = true;
        try { _recording.Dispose(); }
        finally
        {
            try { _transport.Dispose(); }
            finally
            {
                try { _plugins?.Dispose(); }
                finally { Media.Dispose(); }
            }
        }
    }
}
