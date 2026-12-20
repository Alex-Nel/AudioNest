using System.Collections.Immutable;
using AudioNest.Audio.Effects;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>One execution of a prepared graph. Never share processor state or scratch between executions.</summary>
public sealed class RenderPlan : IDisposable
{
    private readonly PreparedGraph _graph;
    private readonly ValidatedProject _snapshot;
    private readonly IDisposable _lease;
    private int _mediaReferences = 1;
    private int _disposed;
    internal ClipSchedule DiskVoices => _graph.DiskVoices;
    internal PageBinding Binding => _mixer.Binding;
    private int _reserved;
    internal PlaybackIo[] PlaybackQueues { get; }

    // A fill pins the plan's single aggregate lease, not every asset again.
    internal MediaPin RetainMedia()
    {
        var count = Volatile.Read(ref _mediaReferences);
        while (count > 0)
        {
            var observed = Interlocked.CompareExchange(ref _mediaReferences, count + 1, count);
            if (observed == count) return new(this);
            count = observed;
        }
        throw new ObjectDisposedException(nameof(RenderPlan));
    }

    internal readonly struct MediaPin(RenderPlan plan) : IDisposable
    {
        public void Dispose() => plan.ReleaseMedia();
    }

    private void ReleaseMedia()
    {
        if (Interlocked.Decrement(ref _mediaReferences) == 0) _lease.Dispose();
    }

    // Control-thread-only reuse snapshot. Lifetime follows this graph, including
    // abandoned preparations. No native instance or mutable DSP state is shared.
    internal IPluginPlanBuilder? PluginCache { get; set; }
    private readonly AudioMixer _mixer;
    private readonly bool _builtIn;
    private long? _nextFrame;
    public PcmFormat Format { get; }
    public long Duration { get; }
    // Share the immutable descriptions so direct offline exports can protect their inputs.
    internal ImmutableArray<AudioAsset> Assets { get; }
    public int NormalizationAnalysisCount => _graph.NormalizationAnalysisCount;
    internal bool ResetOnHandoff { get; set; }
    internal long LiveStateGeneration { get; set; }
    internal IReadOnlyDictionary<(Guid Id, bool Track, int Slot), NormalizationResult> Analyses => _graph.Analyses;

    public RenderPlan(AudioProject project, Func<Guid, AudioBuffer> getBuffer, IAudioEffectFactory? effects = null,
        RenderPlan? previous = null, bool limitOutput = true, IReadOnlySet<Guid>? preparedClips = null,
        bool centerMonoOutput = true, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _snapshot = new(project, previous?._snapshot);
        Format = project.MixFormat();
        Assets = project.Assets;
        Duration = project.Duration;
        _mixer = new AudioMixer(limitOutput, centerMonoOutput);
        _builtIn = effects is null or BuiltInEffectFactory;
        // Resolve each used asset against the current library (or staged
        // replacement) once. Each plan still takes its own aggregate lease.
        var buffers = new Dictionary<Guid, AudioBuffer>();

        AudioBuffer Resolve(Guid id)
        {
            if (buffers.TryGetValue(id, out var buffer)) return buffer;
            cancellationToken.ThrowIfCancellationRequested();
            buffer = getBuffer(id);
            buffers.Add(id, buffer);
            return buffer;
        }

        _graph = RenderPlanBuilder.Build(project, Duration, Resolve, effects ?? BuiltInEffectFactory.Shared, _mixer,
            _builtIn && previous is { _builtIn: true } && previous.Format == Format ? previous._graph : null,
            preparedClips, cancellationToken);
        PlaybackQueues = buffers.Values.Select(b => b.Source).OfType<DiskPcm>().Select(d => d.Io).Distinct().ToArray();
        Reset();
        _lease = AudioBuffer.Retain(buffers.Values);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        ReleaseMedia();
        PluginCache?.Dispose();
    }

    /// <summary>Exact rendering for analysis, plugin preparation and export. Read failures propagate.</summary>
    public void Render(long start, Span<float> output, CancellationToken cancellationToken = default) =>
        RenderCore(start, output, realtime: false, cancellationToken);

    internal ExportMixer? CreateExportMixer() => _builtIn ? ExportMixer.Create(_graph.Tracks, _mixer) : null;

    internal void RenderExport(ExportMixer mixer, long start, Span<float> output, CancellationToken token)
    {
        if (_nextFrame is { } expected && expected != start) Reset();
        try { mixer.Render(start, output, Duration, token); }
        catch
        {
            // Some processors may have advanced farther than their peers.
            Reset();
            throw;
        }
        _nextFrame = start + output.Length / 2;
    }

    // Acquire all voices before processing even the first quantum of a device
    // callback. Mono output may require several stereo renders under one reservation.
    internal bool TryReserve(long start, int frames)
    {
        var inputs = _graph.ReservableInputs;
        var matches = inputs.Overlapping(start, start + frames);
        _reserved = matches.Length;
        for (var i = 0; i < matches.Length; i++)
        {
            var input = inputs[matches[i]];
            var from = Math.Max(start, input.Clip.Start);
            var to = Math.Min(start + frames, input.Clip.End);
            if (from >= to || Binding.TryReserve(input.Realtime, input.Clip.SourceOffset + (from - input.Clip.Start),
                (int)(to - from))) continue;
            Release(start, frames, i);
            return false;
        }
        return true;
    }

    internal void Release(long start, int frames) => Release(start, frames, _reserved);

    private void Release(long start, int frames, int count)
    {
        while (count > 0)
        {
            var input = _graph.ReservableInputs.Match(--count);
            var from = Math.Max(start, input.Clip.Start);
            var to = Math.Min(start + frames, input.Clip.End);
            if (from < to) input.Realtime.Release(input.Clip.SourceOffset + (from - input.Clip.Start), (int)(to - from));
        }
    }

    /// <summary>Device callback path. Only resident reads are allowed.</summary>
    internal bool TryRender(long start, Span<float> output) => RenderCore(start, output, realtime: true, default);

    private bool RenderCore(long start, Span<float> output, bool realtime, CancellationToken cancellationToken)
    {
        output.Clear();
        if (_nextFrame is { } expected && expected != start) Reset();
        var totalFrames = output.Length / Format.Channels;
        for (var offset = 0; offset < totalFrames; offset += AudioMixer.QuantumFrames)
        {
            var frames = Math.Min(AudioMixer.QuantumFrames, totalFrames - offset);
            var block = output.Slice(offset * Format.Channels, frames * Format.Channels);
            if (!_mixer.Mix(_graph.Tracks, start + offset, block, Duration, realtime, cancellationToken))
            {
                output.Clear();
                return false;
            }
        }
        _nextFrame = start <= long.MaxValue - totalFrames ? start + totalFrames : null;
        return true;
    }

    /// <summary>Copy compatible state without changing the previous execution.</summary>
    public void AdoptStateFrom(RenderPlan previous) => TransferState(previous, exchange: false);

    // The callback owns both graphs after reserving the incoming block. Only
    // built-in processors with the same format can exchange private storage.
    internal void TakeLiveStateFrom(RenderPlan previous)
    {
        if (LiveStateGeneration != previous.LiveStateGeneration) return;
        TransferState(previous, _builtIn && previous._builtIn && Format == previous.Format);
    }

    private void TransferState(RenderPlan previous, bool exchange)
    {
        // Explicit reprocessing also discards potentially stale live envelopes and delays.
        if (ResetOnHandoff) return;

        foreach (var track in _graph.Tracks)
        {
            if (!previous._graph.ById.TryGetValue(track.Id, out var oldTrack) || track.Mono != oldTrack.Mono) continue;
            TransferChain(track.Effects, track.Descriptions, oldTrack.Effects, oldTrack.Descriptions, exchange);
            if (track.Stateful.Count == 0 || oldTrack.Stateful.Count == 0) continue;

            // A track adjustment leaves the unmuted voices in identical order.
            // When most clips have state, walk the aligned arrays directly.
            if (exchange && track.Track.Clips == oldTrack.Track.Clips && track.Stateful.Count > track.Clips.Length / 2)
            {
                for (var i = 0; i < track.Clips.Length; i++)
                {
                    var clip = track.Clips[i];
                    var old = oldTrack.Clips[i];
                    TransferChain(clip.Effects, clip.Descriptions, old.Effects, old.Descriptions, exchange);
                }
                continue;
            }

            foreach (var (id, clip) in track.Stateful)
                if (oldTrack.Stateful.TryGetValue(id, out var old))
                    TransferChain(clip.Effects, clip.Descriptions, old.Effects, old.Descriptions, exchange);
        }
    }

    private static void TransferChain(IAudioProcessor[] next, EffectSpec[] descriptions,
        IAudioProcessor[] old, EffectSpec[] oldDescriptions, bool exchange)
    {
        if (ReferenceEquals(next, old)) return;
        for (var i = 0; i < next.Length; i++)
        {
            // The new normalizer keeps its measured gain. Unknown processors
            // always receive their original CopyStateFrom contract.
            var effect = next[i];
            if (exchange && (BuiltInEffectFactory.IsStateless(effect) || effect is PeakNormalizerProcessor)) continue;
            for (var j = 0; j < old.Length; j++)
            {
                if (!ReferenceEquals(descriptions[i], oldDescriptions[j])) continue;

                // Repeated references all inherit the first matching old
                // state. Only the last consumer may take ownership.
                if (exchange && effect is DelayEffectProcessor delay && !UsedAgain(descriptions, i))
                    delay.ExchangeState(old[j]);
                else if (exchange && effect is NoiseReductionProcessor noise && !UsedAgain(descriptions, i))
                    noise.ExchangeState(old[j]);
                else
                    effect.CopyStateFrom(old[j]);
                break;
            }
        }

        static bool UsedAgain(EffectSpec[] descriptions, int index)
        {
            for (var i = index + 1; i < descriptions.Length; i++)
                if (ReferenceEquals(descriptions[index], descriptions[i])) return true;
            return false;
        }
    }

    public void Reset()
    {
        _nextFrame = null;
        foreach (var track in _graph.Tracks)
        {
            AudioMixer.Reset(track.Effects);
            foreach (var (_, clip) in track.Stateful) AudioMixer.Reset(clip.Effects);
        }
    }
}
