using System.Collections.Immutable;
using AudioNest.Audio;
using AudioNest.Audio.Effects;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Plugins;

/// <summary>
/// Bakes only chains containing plugins, preserving source media/domain records.
/// Latency is removed per plugin before mixing. Native lifetimes end here.
/// Playback, seek, live graph replacement and export use immutable RAM or disk sources.
/// </summary>
public sealed class PluginRenderCache(IPluginAudioRenderer renderer, PluginRegistry? registry = null) : IPluginPlanBuilder
{
    private string? _availability;
    private AudioStorage _storage = new();
    private IDisposable? _lease;
    private SemaphoreSlim _jobs = new(1);
    private sealed record Cached(object Description, int Rate, bool Mono, long Duration, AudioBuffer[] Sources, Guid Asset, AudioBuffer Buffer);
    // Indexes are immutable after publication. Each staged plan replaces its own
    // index, so an export or failed preparation cannot evict playback's bakes.
    private IReadOnlyDictionary<Guid, Cached> _cache = ImmutableDictionary<Guid, Cached>.Empty;

    public IPluginPlanBuilder Fork(AudioStorage storage) => new PluginRenderCache(renderer, registry)
    {
        _availability = _availability,
        _cache = _cache,
        _storage = storage,
        _lease = AudioBuffer.Retain(_cache.Values.Select(c => c.Buffer)),
        _jobs = _jobs
    };

    /// <summary>Invalidate prepared audio when plugin availability or registry state changes.</summary>
    public void Clear()
    {
        _cache = ImmutableDictionary<Guid, Cached>.Empty;
        _lease?.Dispose();
        _lease = null;
    }

    public void Dispose() => Clear();

    private string? Availability() => registry is null ? null :
        $"{registry.Revision}:" + string.Join("|", registry.Entries.Select(e => $"{e.Key}:{e.Available}"));

    public bool HasCurrentBakes => _jobs.CurrentCount != 0 && _cache.Count > 0 && _availability == Availability();

    // Clip placement and balance are applied after its bake. A track bake,
    // however, includes the timing, order and balance of all its inputs.
    private static bool SameInput(object previous, object next)
    {
        static bool SameClip(AudioClip a, AudioClip b) =>
            a.AssetId == b.AssetId && a.SourceOffset == b.SourceOffset && a.Length == b.Length &&
            a.Volume == b.Volume && a.Effects == b.Effects;
        if (ReferenceEquals(previous, next)) return true;
        if (previous is AudioClip a && next is AudioClip b) return SameClip(a, b);
        if (previous is not AudioTrack x || next is not AudioTrack y ||
            x.Volume != y.Volume || x.Effects != y.Effects || x.Clips.Length != y.Clips.Length) return false;
        if (x.Clips == y.Clips) return true;
        for (var i = 0; i < x.Clips.Length; i++)
        {
            var left = x.Clips[i];
            var right = y.Clips[i];
            if (left.Start != right.Start || left.Pan != right.Pan || left.Muted != right.Muted ||
                !SameClip(left, right)) return false;
        }
        return true;
    }

    public bool CanReuse(AudioTrack track, AudioClip? clip, int rate, long duration, Func<Guid, AudioBuffer> resolve)
    {
        if (!_cache.TryGetValue(clip?.Id ?? track.Id, out var entry) ||
            entry.Rate != rate || entry.Duration != duration || entry.Mono != (track.Layout == TrackChannelLayout.Mono) ||
            !SameInput(entry.Description, (object?)clip ?? track)) return false;
        if (clip is not null) return ReferenceEquals(entry.Sources[0], resolve(clip.AssetId));
        for (var i = 0; i < track.Clips.Length; i++)
        {
            var input = track.Clips[i];
            var source = resolve(input.AssetId);
            if (!input.Muted && HasPlugins(input.Effects))
            {
                if (!_cache.TryGetValue(input.Id, out var baked) || !SameInput(baked.Description, input) ||
                    !ReferenceEquals(baked.Sources[0], source) || baked.Mono != entry.Mono) return false;
                source = baked.Buffer;
            }
            if (!ReferenceEquals(entry.Sources[i], source)) return false;
        }
        return true;
    }

    private static bool HasPlugins(ImmutableArray<EffectSpec> chain) =>
        !chain.IsEmpty && EffectPackages.Active(chain).Any(e => e.Kind == EffectKind.Plugin);

    // Keep the complete native instance lifetime on a single thread. On macOS
    // retain main-thread hosting until vendor main-thread requirements are verified.
    public async Task<RenderPlan> PrepareAsync(AudioProject project, Func<Guid, AudioBuffer> getBuffer,
        RenderPlan? previous, CancellationToken cancellationToken)
    {
        var revision = registry?.Revision;
        await _jobs.WaitAsync(cancellationToken).ConfigureAwait(OperatingSystem.IsMacOS());
        try
        {
            if (OperatingSystem.IsMacOS()) return PrepareCore(project, getBuffer, previous, cancellationToken);
            var completion = new TaskCompletionSource<RenderPlan>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { completion.SetResult(PrepareCore(project, getBuffer, previous, cancellationToken)); }
                catch (OperationCanceledException e) { completion.SetCanceled(e.CancellationToken); }
                catch (Exception e) { completion.SetException(e); }
            })
            { IsBackground = true, Name = "AudioNest plugin bake" };
            if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            // Release the gate independently of the UI thread: it may be
            // committing a short synchronous edit after cancelling a preview.
            var plan = await completion.Task.ConfigureAwait(false);
            if (revision == registry?.Revision && !cancellationToken.IsCancellationRequested) return plan;
            plan.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The plugin catalog changed during preparation. Please retry.");
        }
        finally { _jobs.Release(); }
    }

    /// <summary>Bake plugin chains into private media before building a playback graph.</summary>
    public RenderPlan Prepare(AudioProject project, Func<Guid, AudioBuffer> getBuffer, RenderPlan? previous = null,
        CancellationToken cancellationToken = default)
    {
        _jobs.Wait(cancellationToken);
        try { return PrepareCore(project, getBuffer, previous, cancellationToken); }
        finally { _jobs.Release(); }
    }

    private RenderPlan PrepareCore(AudioProject project, Func<Guid, AudioBuffer> getBuffer, RenderPlan? previous,
        CancellationToken cancellationToken)
    {
        var created = new List<AudioBuffer>();
        try { return Build(project, getBuffer, previous, cancellationToken, created); }
        finally { foreach (var buffer in created) buffer.Dispose(); }
    }

    private RenderPlan Build(AudioProject project, Func<Guid, AudioBuffer> getBuffer, RenderPlan? previous,
        CancellationToken cancellationToken, List<AudioBuffer> created)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (registry is not null)
        {
            var stamp = Availability();
            if (_availability != stamp) Clear();
            _availability = stamp;
        }
        project.Validate();
        var projectDuration = project.Duration;

        var format = new PcmFormat(project.SampleRate, 2);
        var assets = project.Assets.ToBuilder();
        var buffers = new Dictionary<Guid, AudioBuffer>();
        var staged = new Dictionary<Guid, Cached>();
        var preparedClips = new HashSet<Guid>();

        // Synthetic assets exist only in the prepared graph; the serializable project stays untouched.
        AudioBuffer Resolve(Guid id) => buffers.TryGetValue(id, out var buffer) ? buffer : getBuffer(id);

        // Reuse unchanged audio or stage a replacement without changing the working cache yet.
        Cached PrepareBuffer(Guid id, object description, bool mono, long duration, AudioBuffer[] sources, Action<AudioSpool> render)
        {
            // Layout/rate/source identity all affect audio, even when effect settings are unchanged.
            if (!_cache.TryGetValue(id, out var cached) || !SameInput(cached.Description, description) ||
                cached.Rate != project.SampleRate || cached.Mono != mono || cached.Duration != duration ||
                !cached.Sources.AsSpan().SequenceEqual(sources))
            {
                using var spool = _storage.Create(format, duration);
                render(spool);
                var audio = spool.Complete(cancellationToken);
                created.Add(audio);
                cached = new(description, project.SampleRate, mono, duration, sources, Guid.NewGuid(), audio);
            }

            staged.Add(id, cached);
            assets.Add(new AudioAsset(cached.Asset, "prepared-plugin-audio", cached.Buffer.FrameCount));
            buffers.Add(cached.Asset, cached.Buffer);
            return cached;
        }

        var tracks = ImmutableArray.CreateBuilder<AudioTrack>();
        foreach (var track in project.Tracks)
        {
            var mono = track.Layout == TrackChannelLayout.Mono;
            var clips = ImmutableArray.CreateBuilder<AudioClip>();

            foreach (var clip in track.Clips)
            {
                if (!HasPlugins(clip.Effects) || clip.Muted)
                {
                    clips.Add(clip);
                    continue;
                }

                var source = getBuffer(clip.AssetId);
                if (source.Format != format) throw new InvalidDataException("Plugin source format differs from project.");

                var cached = PrepareBuffer(clip.Id, clip, mono, clip.Length, [source], spool =>
                {
                    // Clip gain and mono folding precede its effect chain; pan stays in the live mixer.
                    var samples = new float[AudioBlock.Frames * 2];
                    var reader = source.Source.Offline;
                    for (long at = 0; at < clip.Length; at += AudioBlock.Frames)
                    {
                        var block = samples.AsSpan(0, (int)Math.Min(AudioBlock.Frames, clip.Length - at) * 2);
                        reader.Read(clip.SourceOffset + at, block, cancellationToken);
                        AudioBlock.ApplyClipInput(block, mono, clip.Volume);
                        spool.Append(block);
                    }

                    Process(spool, clip.Effects, format, cancellationToken);
                });

                // The baked source already includes clip effects and gain, so remove
                // those from the prepared record to avoid applying them a second time.
                clips.Add(clip with { AssetId = cached.Asset, SourceOffset = 0, Volume = 1, Effects = [] });

                // Remember folding was already done; downstream mixing must not average it again.
                preparedClips.Add(clip.Id);
            }

            var prepared = track with { Clips = clips.ToImmutable() };

            // Effects can be inserted on an empty track before any media exists.
            // Keep their descriptions in the domain, but no native/built-in chain
            // should be instantiated for a zero-duration prepared project.
            var bakeTrack = HasPlugins(track.Effects);
            if (bakeTrack && projectDuration == 0)
                prepared = prepared with { Effects = [] };

            if (bakeTrack && projectDuration > 0)
            {
                var duration = projectDuration;
                var cached = PrepareBuffer(track.Id, track, mono, duration, prepared.Clips.Select(c => Resolve(c.AssetId)).ToArray(), spool =>
                {
                    // Raw track mix: final output ceiling belongs after all track processing.
                    var sourceProject = project with
                    {
                        Assets = assets.ToImmutable(),
                        Tracks = [prepared with { Muted = false, Solo = false, Pan = 0, Effects = [] }]
                    };

                    using var sourcePlan = new RenderPlan(sourceProject, Resolve, limitOutput: false, preparedClips: preparedClips,
                        centerMonoOutput: false, cancellationToken: cancellationToken);
                    var scratch = new float[AudioBlock.Frames * 2];
                    for (long at = 0; at < duration; at += AudioBlock.Frames)
                    {
                        var block = scratch.AsSpan(0, (int)Math.Min(AudioBlock.Frames, duration - at) * 2);
                        sourcePlan.Render(at, block, cancellationToken);
                        spool.Append(block);
                    }
                    Process(spool, track.Effects, format, cancellationToken);
                });

                // Replace the baked track mix with one synthetic full-duration clip.
                // Track pan and final mono centering still belong to the live render plan.
                prepared = prepared with
                {
                    Volume = 1,
                    Effects = [],
                    Clips = [new AudioClip { Id = Guid.NewGuid(), AssetId = cached.Asset, Length = duration, Name = track.Name }]
                };
            }

            tracks.Add(prepared);
        }

        var plan = new RenderPlan(project with { Assets = assets.ToImmutable(), Tracks = tracks.ToImmutable() }, Resolve,
            previous: previous, preparedClips: preparedClips, cancellationToken: cancellationToken);

        // Publish the cache only after the entire graph succeeds; failed native
        // preparation must not retain partial buffers or evict the working ones.
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = AudioBuffer.Retain(buffers.Values);
            _lease?.Dispose();
            _lease = next;
            _cache = staged;
            return plan;
        }
        catch { plan.Dispose(); throw; }
    }

    /// <summary>Process active built-in and native effects in their original serial order.</summary>
    private void Process(AudioSpool spool, ImmutableArray<EffectSpec> chain, PcmFormat format, CancellationToken cancellationToken)
    {
        // Preserve serial order across built-in/native boundaries, including normalizer input scans.
        var audio = new SpoolAudioStream(spool, format.SampleRate, cancellationToken);
        foreach (var spec in EffectPackages.Active(chain))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (spec.Bypassed) continue;

            if (spec.Kind == EffectKind.Plugin)
            {
                renderer.Process(spec.Plugin!, audio);
                continue;
            }

            var effect = BuiltInEffectFactory.Shared.Create(spec, format);
            if (effect is IPeakNormalizer normalizer)
            {
                // The working store contains the actual output of every preceding effect,
                // including plugins, so normalization measures the correct input.
                double peak = 0;
                audio.Scan(block => peak = AudioBlock.Peak(block, peak));
                normalizer.SetInputPeak(peak);
            }

            audio.Transform(block =>
            {
                effect.Process(block);
                foreach (var sample in block)
                    if (!float.IsFinite(sample)) throw new InvalidDataException("Effect chain produced non-finite audio.");
            });
        }
    }
}
