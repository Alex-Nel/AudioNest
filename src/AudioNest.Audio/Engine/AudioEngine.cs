using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Audio;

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
    IAudioTransport Transport { get; }
    IRecordingService Recording { get; }
    IAudioLibrary Media { get; }
    IWaveformProvider Waveforms { get; }
    IAudioDeviceService Devices { get; }
    IAudioExportService Export { get; }
    AudioEngineState State { get; }
    RenderPlan Prepare(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null);
    Task<RenderPlan> PrepareAsync(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null,
        CancellationToken cancellationToken = default);
    /// <summary>Publish a fresh plan. Only stopped replacements can set the cursor.
    /// On failure the prior plan and cursor remain installed.</summary>
    void Publish(RenderPlan plan, bool live, long? position = null);
    void Preview(AudioProject project);
    void RefreshPlugins(AudioProject project);
}

/// <summary>Owns one playback graph and capture session. The host owns the shared hardware backend.</summary>
public sealed class AudioEngine : IAudioEngine
{
    private readonly AudioTransport _transport;
    private readonly RecordingService _recording;
    private readonly IPluginPlanBuilder? _plugins;
    private RenderPlan? _current;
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
        Devices = new AudioDeviceService(backend, _transport);
        Export = new AudioExportService(backend, (project, token) => PrepareAsync(project, cancellationToken: token));
    }

    public IAudioTransport Transport => _transport;
    public IRecordingService Recording => _recording;
    public IAudioLibrary Media { get; }
    public IWaveformProvider Waveforms => Media;
    public IAudioDeviceService Devices { get; }
    public IAudioExportService Export { get; }
    public AudioEngineState State => new(Transport.State, Recording.State, _lifetime.PreparationError);

    private RenderPlan? PreparePlugins(AudioProject project, Func<Guid, AudioBuffer> getBuffer, CancellationToken token)
    {
        if (_plugins is null) return null;
        static bool HasPlugins(IEnumerable<EffectSpec> chain) =>
            EffectPackages.Active(chain).Any(effect => effect.Kind == EffectKind.Plugin);
        if (!project.Tracks.Any(t => HasPlugins(t.Effects) || t.Clips.Any(c => HasPlugins(c.Effects)))) return null;
        var cache = (_current?.PluginCache ?? _plugins).Fork();
        var plan = cache.Prepare(project, getBuffer, _current, token);
        plan.PluginCache = cache;
        return plan;
    }

    private AudioBuffer Resolve(Guid id, PcmFormat format, IReadOnlyDictionary<Guid, AudioBuffer>? staged) =>
        staged is not null && staged.TryGetValue(id, out var source) ? source : Media[id, format];

    // Interactive edits need immediate success/failure before the UI commits their metadata.
    public RenderPlan Prepare(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null)
    {
        _lifetime.EnsureIdle();
        var format = new PcmFormat(project.SampleRate, 2);
        AudioBuffer GetBuffer(Guid id) => Resolve(id, format, staged);
        return PreparePlugins(project, GetBuffer, default)
            ?? new RenderPlan(project, GetBuffer, previous: _current);
    }

    // File jobs can prepare built-in DSP and scan normalization on a worker. Resolve the
    // library first; the worker only sees immutable media and the previous analysis keys.
    public Task<RenderPlan> PrepareAsync(AudioProject project, IReadOnlyDictionary<Guid, AudioBuffer>? staged = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _lifetime.EnsureIdle();
        var format = new PcmFormat(project.SampleRate, 2);
        var sources = project.Assets.ToDictionary(a => a.Id, a => Resolve(a.Id, format, staged));
        var previous = _current;
        AudioBuffer GetBuffer(Guid id) => sources[id];
        if (PreparePlugins(project, GetBuffer, cancellationToken) is { } native) return Task.FromResult(native);
        return Task.Run(() => new RenderPlan(project, GetBuffer, previous: previous, cancellationToken: cancellationToken),
            cancellationToken);
    }

    public void Publish(RenderPlan plan, bool live, long? position = null)
    {
        _lifetime.EnsureIdle();
        if (live && position.HasValue) throw new ArgumentException("Live updates cannot move the cursor.", nameof(position));
        if (live) _transport.UpdatePlan(plan);
        else _transport.SetPlan(plan, position);
        _current = plan;
        _lifetime.PreparationError = null;
    }

    public void Preview(AudioProject project) => Publish(Prepare(project), live: true);

    public void RefreshPlugins(AudioProject project)
    {
        _lifetime.EnsureIdle();
        try { Preview(project); }
        catch (Exception error)
        {
            _lifetime.PreparationError = error;
            _transport.Pause();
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
                _current = null;
                Media.Dispose();
            }
        }
    }
}
