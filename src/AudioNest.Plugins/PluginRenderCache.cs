using System.Collections.Immutable;
using AudioNest.Audio;
using AudioNest.Audio.Effects;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Plugins;

/// <summary>
/// Bakes chains containing plugins or RNNoise, preserving source media/domain records.
/// Latency is removed per plugin before mixing. Native lifetimes end here.
/// Playback, seek, live graph replacement and export use immutable RAM or disk sources.
/// </summary>
public sealed partial class PluginRenderCache(IPluginAudioRenderer renderer, PluginRegistry? registry = null) : IPluginPlanBuilder
{
    private string? _availability;
    private AudioStorage? _storage;
    private IDisposable? _lease;
    private PluginBakeScheduler? _jobs;
    private PluginBakeScheduler Jobs => LazyInitializer.EnsureInitialized(ref _jobs, static () => new());

    // One previous length per unchanged track, bounded across the whole index.
    // These are existing storage-backed buffers, never copies or a chain of history.
    private const long AlternateFrames = 16 * 1024 * 1024 / ProjectPcm.BytesPerFrame;
    private sealed record Bake(Guid Asset, AudioBuffer Buffer, long Ticks, Checkpoint[] Points);
    private enum Hosting { Managed, Serial, Parallel }
    private sealed record Cached(object Description, int Rate, bool Mono, AudioBuffer[] Sources, Bake Current, Bake? Alternate)
    {
        public Bake? Find(long duration)
        {
            if (Current.Buffer.FrameCount == duration) return Current;
            if (Alternate?.Buffer.FrameCount == duration) return Alternate;
            return Current.Buffer.FrameCount > duration && Description is AudioTrack track &&
                CanTrimOutput(track.Effects) ? Current : null;
        }
    }

    // The raw track mix ends in zeros. A leading RNNoise already reads zeros
    // beyond EOF, so a longer run has the same prefix even at fractional rates.
    // Only causal stages may follow: another RNNoise can see the first one's tail,
    // a normalizer scans the end, and a VST can depend on its final block size.
    private static bool CanTrimOutput(ImmutableArray<EffectSpec> effects)
    {
        using var chain = EffectPackages.Active(effects).GetEnumerator();
        if (!chain.MoveNext() || chain.Current.Kind != EffectKind.RNNoise) return false;
        while (chain.MoveNext())
            if (chain.Current.Kind is not (EffectKind.Gain or EffectKind.HardLimiter or EffectKind.Compressor
                or EffectKind.Limiter or EffectKind.NoiseReduction or EffectKind.Amplifier or EffectKind.Reverb
                or EffectKind.Echo or EffectKind.Distortion)) return false;
        return true;
    }

    private static IEnumerable<AudioBuffer> Buffers(IEnumerable<Cached> entries)
    {
        foreach (var entry in entries)
        {
            yield return entry.Current.Buffer;
            foreach (var point in entry.Current.Points) yield return point.Buffer;
            if (entry.Alternate is { } other) yield return other.Buffer;
        }
    }

    // Indexes are immutable after publication. Each staged plan replaces its own
    // index, so an export or failed preparation cannot evict playback's bakes.
    private IReadOnlyDictionary<Guid, Cached> _cache = ImmutableDictionary<Guid, Cached>.Empty;

    private bool _capture = true;

    public IPluginPlanBuilder Fork(AudioStorage storage, AudioPreparation mode = AudioPreparation.Edit)
    {
        var fork = new PluginRenderCache(renderer, registry)
        {
            _storage = storage,
            _capture = mode != AudioPreparation.Transient,
            _jobs = Jobs
        };
        if (mode == AudioPreparation.Reprocess) return fork;
        fork._availability = _availability;
        fork._cache = _cache;
        fork._lease = AudioBuffer.Retain(Buffers(_cache.Values));
        return fork;
    }

    // A mix with no active bakes bypasses the plugin scheduler entirely. Keep
    // a private lease on unchanged results so a solo toggle need not rebake.
    public IPluginPlanBuilder? ForkDeferred(AudioProject project)
    {
        // Keep the original catalog stamp. HasCurrentBakes and Build will
        // check it before reuse, without probing plugin files while muted.
        if (_cache.Count == 0) return null;
        var retained = new Dictionary<Guid, Cached>();
        var selection = new TrackSelection(project);
        foreach (var track in project.Tracks)
        {
            if (!selection.Includes(track))
            {
                KeepTrack(retained, project.SampleRate, track);
                continue;
            }
            foreach (var clip in track.Clips)
                if (clip.Muted) KeepDeferred(retained, project.SampleRate, track, clip);
        }
        if (retained.Count == 0) return null;
        return new PluginRenderCache(renderer, registry)
        {
            _jobs = Jobs, _availability = _availability, _cache = retained,
            _lease = AudioBuffer.Retain(Buffers(retained.Values))
        };
    }

    private void KeepTrack(Dictionary<Guid, Cached> staged, int rate, AudioTrack track)
    {
        if (_cache.Count == 0) return;
        KeepDeferred(staged, rate, track, null);
        foreach (var clip in track.Clips) KeepDeferred(staged, rate, track, clip);
    }

    // No media lookups while excluded. Only carry the current render for
    // unchanged inputs. Recheck actual sources and duration when audible.
    private void KeepDeferred(Dictionary<Guid, Cached> staged, int rate, AudioTrack track, AudioClip? clip)
    {
        var id = clip?.Id ?? track.Id;
        var effects = clip?.Effects ?? track.Effects;
        if (effects.IsEmpty || !_cache.TryGetValue(id, out var entry) || entry.Rate != rate ||
            entry.Mono != (track.Layout == TrackChannelLayout.Mono) ||
            EffectsOf(entry.Description) != effects ||
            !SameInput(entry.Description, (object?)clip ?? track, compareChain: false)) return;

        staged.Add(id, entry.Alternate is null ? entry : entry with { Alternate = null });
    }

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

    public bool HasCurrentBakes => Jobs.Idle && _cache.Count > 0 && _availability == Availability();

    // Clip placement and balance are applied after its bake. A track bake,
    // however, includes the timing, order and balance of all its inputs.
    private static bool SameEffects(ImmutableArray<EffectSpec> left, ImmutableArray<EffectSpec> right) =>
        left == right || EffectPackages.Active(left).SequenceEqual(EffectPackages.Active(right));

    private static bool SameInput(object previous, object next, bool compareChain = true)
    {
        static bool SameClip(AudioClip a, AudioClip b) =>
            a.AssetId == b.AssetId && a.SourceOffset == b.SourceOffset && a.Length == b.Length &&
            a.Volume == b.Volume;
        if (ReferenceEquals(previous, next)) return true;
        if (previous is AudioClip a && next is AudioClip b)
            return SameClip(a, b) && (!compareChain || SameEffects(a.Effects, b.Effects));
        if (previous is not AudioTrack x || next is not AudioTrack y ||
            x.Volume != y.Volume ||
            (compareChain && !SameEffects(x.Effects, y.Effects))) return false;
        if (x.Clips == y.Clips) return true;

        // Compare the voices in summation order. Editing a muted clip can
        // still change the overall duration, which Find checks separately.
        var index = 0;
        foreach (var left in x.Clips)
        {
            if (left.Muted) continue;
            while (index < y.Clips.Length && y.Clips[index].Muted) index++;
            if (index == y.Clips.Length) return false;
            var right = y.Clips[index++];
            if (left.Start != right.Start || left.Pan != right.Pan ||
                !SameClip(left, right) || !SameEffects(left.Effects, right.Effects)) return false;
        }
        while (index < y.Clips.Length && y.Clips[index].Muted) index++;
        return index == y.Clips.Length;
    }

    public bool CanReuse(AudioTrack track, AudioClip? clip, int rate, long duration, Func<Guid, AudioBuffer> resolve)
    {
        if (!_cache.TryGetValue(clip?.Id ?? track.Id, out var entry) ||
            entry.Rate != rate || entry.Mono != (track.Layout == TrackChannelLayout.Mono) ||
            !SameInput(entry.Description, (object?)clip ?? track) || entry.Find(duration) is null) return false;
        if (clip is not null) return ReferenceEquals(entry.Sources[0], resolve(clip.AssetId));
        var index = 0;
        foreach (var input in track.Clips)
        {
            if (input.Muted) continue;
            var source = resolve(input.AssetId);
            if (EffectPackages.RequiresBake(input.Effects))
            {
                if (!_cache.TryGetValue(input.Id, out var baked) || !SameInput(baked.Description, input) ||
                    !ReferenceEquals(baked.Sources[0], source) || baked.Mono != entry.Mono) return false;
                source = baked.Current.Buffer;
            }
            if (!ReferenceEquals(entry.Sources[index++], source)) return false;
        }
        return true;
    }

    // A completed bake can still be obsolete if the catalog changed while queued.
    public async Task<RenderPlan> PrepareAsync(AudioProject project, Func<Guid, AudioBuffer> getBuffer,
        RenderPlan? previous, CancellationToken cancellationToken)
    {
        var revision = registry?.Revision;
        var plan = await Jobs.RunAsync(() => PrepareCore(project, getBuffer, previous, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        if (revision == registry?.Revision && !cancellationToken.IsCancellationRequested) return plan;

        plan.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException("The plugin catalog changed during preparation. Please retry.");
    }

    /// <summary>Bake plugin chains into private media before building a playback graph.</summary>
    public RenderPlan Prepare(AudioProject project, Func<Guid, AudioBuffer> getBuffer, RenderPlan? previous = null,
        CancellationToken cancellationToken = default)
    {
        return Jobs.Run(() => PrepareCore(project, getBuffer, previous, cancellationToken), cancellationToken);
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

        var format = project.MixFormat();
        var assets = project.Assets.ToBuilder();
        var buffers = new Dictionary<Guid, AudioBuffer>();
        var staged = new Dictionary<Guid, Cached>();
        var pressure = new CheckpointPressure();
        var remaining = AlternateFrames;
        var preparedClips = new HashSet<Guid>();

        // Synthetic assets exist only in the prepared graph; the serializable project stays untouched.
        AudioBuffer Resolve(Guid id) => buffers.TryGetValue(id, out var buffer) ? buffer : getBuffer(id);

        // Workers only read the previous index and write private spools. Publish
        // in project order so cache budgets never depend on completion order.
        using var workers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var workerToken = workers.Token;
        var pending = new List<Action<IPluginAudioRenderer>>();
        var publications = new List<Action>();
        var parallel = renderer is PluginAudioRenderer native && ReferenceEquals(native.Registry, registry) &&
            registry is { ParallelEnabled: true } && !OperatingSystem.IsMacOS() && OfflineWork.CanSplit;
        var allowed = new Dictionary<string, PluginRegistration>();
        var nativePending = false;

        Hosting HostingFor(ImmutableArray<EffectSpec> effects)
        {
            var hosting = Hosting.Managed;
            foreach (var effect in EffectPackages.Active(effects))
            {
                if (effect.Kind != EffectKind.Plugin) continue;
                if (!parallel) return Hosting.Serial;
                var spec = effect.Plugin!;
                if (!allowed.ContainsKey(spec.Key))
                {
                    if (registry!.Find(spec) is not { AllowsParallel: true } entry) return Hosting.Serial;
                    allowed.Add(spec.Key, entry);
                }
                hosting = Hosting.Parallel;
            }
            return hosting;
        }

        void Flush()
        {
            if (pending.Count == 0) return;
            if (nativePending && pending.Count > 1)
            {
                var batch = new NativeBakeBatch(allowed);
                batch.Run(pending.Count, i => pending[i](batch), workerToken);
            }
            else OfflineWork.Run(pending.Count, i => pending[i](renderer), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var publish in publications) publish();
            pending.Clear();
            publications.Clear();
            nativePending = false;
        }

        void PrepareBuffer(Guid id, object description, bool mono, long duration, AudioBuffer[] sources, Action<AudioSpool> render)
        {
            // Layout/rate/source identity all affect audio, even when effect settings are unchanged.
            if (_cache.TryGetValue(id, out var cached) && (!SameInput(cached.Description, description, compareChain: false) ||
                cached.Rate != project.SampleRate || cached.Mono != mono ||
                !cached.Sources.AsSpan().SequenceEqual(sources))) cached = null;

            // Only the outer chain may differ. Clip effects within a raw track
            // mix are part of its input and must already have matched above.
            var prior = cached;
            if (cached is not null && !SameEffects(EffectsOf(cached.Description), EffectsOf(description))) cached = null;
            var current = cached?.Find(duration);
            void Render(IPluginAudioRenderer host)
            {
                var storage = _storage!;
                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    current = RenderChain(host, storage, format, duration, description, mono, sources,
                        prior, render, created, pressure, workerToken);
                    storage.RecordBake(start, true);
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    storage.RecordBake(start, false);
                    // Stop long sibling renders before unwinding the shared leases.
                    workers.Cancel();
                    throw;
                }
            }

            void Publish() => Stage(id, description, mono, sources, current!, cached);
            if (current is not null)
            {
                _storage?.RecordBakeReuse();
                if (pending.Count == 0) Publish();
                else publications.Add(Publish);
                return;
            }

            _storage ??= new AudioStorage();
            // A single unverified member serializes the whole active chain.
            // Caller-supplied readers and renderers retain their original thread.
            var hosting = HostingFor(EffectsOf(description));
            if (hosting == Hosting.Serial || sources.Any(s => s.Source is not (MemoryAudioSource or DiskPcm)))
            {
                Flush();
                Render(renderer);
                Publish();
            }
            else
            {
                nativePending |= hosting == Hosting.Parallel;
                pending.Add(Render);
                publications.Add(Publish);
            }
        }

        void Stage(Guid id, object description, bool mono, AudioBuffer[] sources, Bake current, Cached? cached)
        {
            // A new duration must still process every frame, including silence.
            // Keep the previous result for undo/redo unless the longer bake covers it.
            var alternate = ReferenceEquals(current, cached?.Current) ? cached.Alternate : cached?.Current;
            if (alternate is not null)
            {
                if (alternate.Buffer.FrameCount > remaining ||
                    (description is AudioTrack track && CanTrimOutput(track.Effects))) alternate = null;
                else
                {
                    remaining -= alternate.Buffer.FrameCount;
                    if (alternate.Points.Length != 0) alternate = alternate with { Points = [] };
                }
            }

            staged.Add(id, new(description, project.SampleRate, mono, sources, current, alternate));
            assets.Add(new AudioAsset(current.Asset, "prepared-plugin-audio", current.Buffer.FrameCount));
            buffers.Add(current.Asset, current.Buffer);
        }

        // Keep all track metadata in the graph: excluded clips can set the
        // timeline end, and a muted solo still affects the rest of the mix.
        var selection = new TrackSelection(project);
        var tracks = ImmutableArray.CreateBuilder<AudioTrack>(project.Tracks.Length);
        var firstTrack = 0;
        foreach (var track in project.Tracks)
        {
            tracks.Add(track);
            if (!selection.Includes(track))
            {
                KeepTrack(staged, project.SampleRate, track);
                continue;
            }
            var mono = track.Layout == TrackChannelLayout.Mono;

            foreach (var clip in track.Clips)
            {
                if (clip.Muted)
                {
                    KeepDeferred(staged, project.SampleRate, track, clip);
                    continue;
                }
                if (!EffectPackages.RequiresBake(clip.Effects)) continue;

                var source = getBuffer(clip.AssetId);
                if (source.Format != format) throw new InvalidDataException("Plugin source format differs from project.");

                PrepareBuffer(clip.Id, clip, mono, clip.Length, [source], spool =>
                {
                    // Clip gain and mono folding precede its effect chain; pan stays in the live mixer.
                    // Custom readers retain their original request size.
                    var batch = source.IsDiskBacked || (spool.IsDiskBacked && source.Source is MemoryAudioSource);
                    var frames = batch ? SpoolAudioStream.DiskFrames : AudioBlock.Frames;
                    using var samples = new OfflineScratch(frames * 2);
                    var reader = source.Source.Offline;
                    for (long at = 0; at < clip.Length; at += frames)
                    {
                        var block = samples.Samples[..((int)Math.Min(frames, clip.Length - at) * 2)];
                        reader.Read(clip.SourceOffset + at, block, workerToken);
                        AudioBlock.ApplyClipInput(block, mono, clip.Volume);
                        spool.Append(block);
                    }
                });

                preparedClips.Add(clip.Id);
            }

            // Serial native tracks retain project order. Eligible tracks can
            // wait for the clip phase, then render together from immutable PCM.
            if (!track.Effects.IsEmpty && HostingFor(track.Effects) == Hosting.Serial) FinishTracks();
        }
        FinishTracks();

        void FinishTracks()
        {
            Flush();
            var inputs = assets.ToImmutable();
            for (var i = firstTrack; i < tracks.Count; i++)
                if (selection.Includes(tracks[i])) PrepareTrack(i, inputs);
            Flush();
            for (; firstTrack < tracks.Count; firstTrack++)
            {
                var track = tracks[firstTrack];
                if (!selection.Includes(track) || !staged.TryGetValue(track.Id, out var entry)) continue;
                // Track pan and final mono centering still belong to the live mixer.
                tracks[firstTrack] = track with
                {
                    Volume = 1, Effects = [],
                    Clips = [new AudioClip { AssetId = entry.Current.Asset, Length = projectDuration, Name = track.Name }]
                };
            }
        }

        void PrepareTrack(int index, ImmutableArray<AudioAsset> inputAssets)
        {
            var track = tracks[index];
            var mono = track.Layout == TrackChannelLayout.Mono;
            // Clip gain and folding were already applied by the clip worker.
            // Keep untouched clip arrays intact for incremental graph updates.
            ImmutableArray<AudioClip>.Builder? replacements = null;
            for (var i = 0; i < track.Clips.Length && preparedClips.Count != 0; i++)
            {
                var clip = track.Clips[i];
                if (!preparedClips.Contains(clip.Id)) continue;
                replacements ??= track.Clips.ToBuilder();
                replacements[i] = clip with
                {
                    AssetId = staged[clip.Id].Current.Asset, SourceOffset = 0, Volume = 1, Effects = []
                };
            }
            var prepared = replacements is null ? track : track with { Clips = replacements.MoveToImmutable() };

            // Effects can be inserted on an empty track before any media exists.
            // Keep their descriptions in the domain, but no native/built-in chain
            // should be instantiated for a zero-duration prepared project.
            var bakeTrack = EffectPackages.RequiresBake(track.Effects);
            if (bakeTrack && projectDuration == 0)
                prepared = prepared with { Effects = [] };

            if (bakeTrack && projectDuration > 0)
            {
                var duration = projectDuration;
                // Keep the cache key in the same compact order as CanReuse.
                var count = 0;
                foreach (var clip in prepared.Clips)
                    if (!clip.Muted) count++;
                var sources = new AudioBuffer[count];
                var next = 0;
                foreach (var clip in prepared.Clips)
                    if (!clip.Muted) sources[next++] = Resolve(clip.AssetId);

                PrepareBuffer(track.Id, track, mono, duration, sources, spool =>
                {
                    // Raw track mix: final output ceiling belongs after all track processing.
                    var sourceProject = project with
                    {
                        Assets = inputAssets,
                        Tracks = [prepared with { Muted = false, Solo = false, Pan = 0, Effects = [] }]
                    };

                    var inputs = new Dictionary<Guid, AudioBuffer>();
                    var sourceIndex = 0;
                    foreach (var clip in prepared.Clips)
                        if (!clip.Muted) inputs[clip.AssetId] = sources[sourceIndex++];
                    using var sourcePlan = new RenderPlan(sourceProject, id => inputs[id], limitOutput: false, preparedClips: preparedClips,
                        centerMonoOutput: false, cancellationToken: workerToken);

                    // RenderPlan still mixes 1,024 frames at a time. Batch only the spool writes.
                    var frames = spool.IsDiskBacked ? SpoolAudioStream.DiskFrames : AudioBlock.Frames;
                    using var scratch = new OfflineScratch(frames * 2);
                    for (long at = 0; at < duration; at += frames)
                    {
                        var block = scratch.Samples[..((int)Math.Min(frames, duration - at) * 2)];
                        sourcePlan.Render(at, block, workerToken);
                        spool.Append(block);
                    }
                });
            }
            tracks[index] = prepared;
        }

        var plan = new RenderPlan(project with { Assets = assets.ToImmutable(), Tracks = tracks.MoveToImmutable() }, Resolve,
            previous: previous, preparedClips: preparedClips, cancellationToken: cancellationToken);

        // Publish the cache only after the entire graph succeeds; failed native
        // preparation must not retain partial buffers or evict the working ones.
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_capture && _storage is not null) pressure.Trim(staged, _storage);
            var next = AudioBuffer.Retain(Buffers(staged.Values));
            _lease?.Dispose();
            _lease = next;
            _cache = staged;
            return plan;
        }
        catch { plan.Dispose(); throw; }
    }

    // Use one disk pass for adjacent built-ins. A normalizer needs the complete
    // upstream signal. Native stages have their own read/write and latency rules.
    // Retain checkpoint opportunities after costly stages in interactive edits.
    internal static int PassEnd(EffectSpec[] chain, int start, bool capture)
    {
        // Flattened packages can contain thousands of stages. Bound both live
        // processor state and work between per-block cancellation checks.
        const int maxStages = 16;
        var end = Math.Min(chain.Length, start + maxStages);
        var delay = false;
        for (var i = start; i < end; i++)
        {
            var kind = chain[i].Kind;
            if (kind is EffectKind.Plugin or EffectKind.RNNoise or EffectKind.Normalizer)
                return i == start ? i + 1 : i;

            // Never accumulate a chain's worth of long delay buffers in a pass.
            if (kind is EffectKind.Echo or EffectKind.Reverb)
            {
                if (delay) return i;
                delay = true;
            }
            if (capture && kind is not (EffectKind.Gain or EffectKind.Amplifier or EffectKind.HardLimiter))
                return i + 1;
        }
        return end;
    }

    private static void ProcessPass(IPluginAudioRenderer host, SpoolAudioStream audio, ReadOnlySpan<EffectSpec> pass,
        PcmFormat format, double? inputPeak, CancellationToken token)
    {
        var spec = pass[0];
        if (spec.Kind == EffectKind.RNNoise)
        {
            audio.RunSequential(stream => RNNoiseRenderer.Process(stream, token));
            return;
        }
        if (spec.Kind == EffectKind.Plugin)
        {
            if (host is PluginAudioRenderer or NativeBakeBatch)
                audio.RunSequential(stream => host.Process(spec.Plugin!, stream));
            else host.Process(spec.Plugin!, audio);
            return;
        }

        var first = BuiltInEffectFactory.Shared.Create(spec, format);
        if (first is IPeakNormalizer normalizer)
        {
            if (inputPeak is { } peak) normalizer.SetInputPeak(peak);
            else
            {
                // Track mixes, transformed audio and restored checkpoints need
                // a measurement of the actual upstream output.
                double measured = 0;
                audio.VisitBuiltIns(block => measured = AudioBlock.Peak(block, measured), write: false);
                normalizer.SetInputPeak(measured);
            }
        }

        // Reuse each processor for the entire pass. Validate after every stage
        // so a later limiter cannot hide an overflow from an earlier gain.
        IAudioProcessor[] rest = pass.Length == 1 ? [] : new IAudioProcessor[pass.Length - 1];
        for (var i = 0; i < rest.Length; i++)
            rest[i] = BuiltInEffectFactory.Shared.Create(pass[i + 1], format);
        audio.VisitBuiltIns(block =>
        {
            Apply(first, block);
            foreach (var effect in rest) Apply(effect, block);
        }, write: true);

        static void Apply(IAudioProcessor effect, Span<float> block)
        {
            effect.Process(block);
            if (!AudioBlock.WithinCeiling(block, float.MaxValue))
                throw new InvalidDataException("Effect chain produced non-finite audio.");
        }
    }
}
