using AudioNest.Audio.Effects;
using AudioNest.Domain;
using System.Collections.Immutable;

namespace AudioNest.Audio;

/// <summary>Compile on the control thread or a preparation worker. No builder survives publication.</summary>
internal static class RenderPlanBuilder
{
    public static PreparedGraph Build(AudioProject project, long duration, Func<Guid, AudioBuffer> getBuffer,
        IAudioEffectFactory effects, AudioMixer mixer, PreparedGraph? previous, IReadOnlySet<Guid>? preparedClips,
        CancellationToken cancellationToken)
    {
        var format = project.MixFormat();
        var analyzer = new NormalizationAnalyzer(mixer, duration, cancellationToken);
        var analyses = new Dictionary<(Guid, bool, int), NormalizationResult>();
        var scans = 0;
        var clipScans = new List<Action<NormalizationAnalyzer>>();
        var trackScans = new List<Action<NormalizationAnalyzer>>();

        void Analyze(List<Action<NormalizationAnalyzer>> jobs)
        {
            if (jobs.Count < 2 || !OfflineWork.CanSplit)
            {
                foreach (var job in jobs) job(analyzer);
                return;
            }

            // Give each worker private scratch and balance short and long scans.
            var next = -1;
            OfflineWork.Run(Math.Min(jobs.Count, OfflineWork.Width), lane =>
            {
                var worker = lane == 0 ? analyzer : new NormalizationAnalyzer(new AudioMixer(false, false), duration, cancellationToken);
                while (true)
                {
                    var index = Interlocked.Increment(ref next);
                    if (index >= jobs.Count) break;
                    jobs[index](worker);
                }
            }, cancellationToken);
        }

        static EffectSpec[] Describe(ImmutableArray<EffectSpec> chain) =>
            chain.IsEmpty ? [] : EffectPackages.Active(chain).ToArray();

        IAudioProcessor[] Prepare(EffectSpec[] descriptions, Guid id, PreparedClip[] clips, bool mono, float volume,
            ClipSchedule? schedule = null, AudioBuffer? source = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (descriptions.Length == 0) return [];
            var processors = new IAudioProcessor[descriptions.Length];
            Action<NormalizationAnalyzer>? pending = null;
            for (var i = 0; i < descriptions.Length; i++)
            {
                var processor = effects.Create(descriptions[i], format);
                processors[i] = processor;
                if (processor is not IPeakNormalizer normalizer) continue;
                var prefix = descriptions[..i];
                var track = schedule is not null;
                var key = (id, track, i);
                if (effects is BuiltInEffectFactory && previous is not null &&
                    previous.Analyses.TryGetValue(key, out var old) && old.Matches(clips, mono, volume, prefix, track, duration))
                {
                    analyses[key] = new(clips, mono, volume, prefix, old.Peak, duration, old.CompleteEnd);
                    normalizer.SetInputPeak(old.Peak);
                    continue;
                }

                scans++;
                var upstream = processors[..i];
                void Scan(NormalizationAnalyzer worker)
                {
                    long? completeEnd = null;
                    var peak = schedule is null ? worker.AnalyzeClip(clips[0], upstream, source) :
                        worker.AnalyzeTrack(clips, schedule, volume, upstream, out completeEnd);
                    normalizer.SetInputPeak(peak);
                    if (effects is BuiltInEffectFactory)
                        lock (analyses) analyses[key] = new(clips, mono, volume, prefix, peak, duration, completeEnd);
                }

                // Custom factories may depend on setup order. Built-in chains
                // run as one job so later normalizers see earlier settings.
                if (effects is not BuiltInEffectFactory) Scan(analyzer);
                else pending += Scan;
            }
            if (pending is not null) (schedule is null ? clipScans : trackScans).Add(pending);
            return processors;
        }

        PreparedClip CompileClip(AudioClip clip, bool mono, PreparedClip? old)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var buffer = getBuffer(clip.AssetId);
            if (buffer.Format != format || clip.SourceOffset + clip.Length > buffer.FrameCount)
                throw new InvalidDataException("Decoded audio does not match the project.");

            var fold = mono && preparedClips?.Contains(clip.Id) != true;
            if (old is not null && old.Clip.Effects != clip.Effects) old = null;
            var shared = old is not null && BuiltInEffectFactory.CanShare(old.Effects) ? old : null;

            // Built-in voices have immutable readers. A custom source can
            // issue stateful readers and must be asked again for each plan.
            if (shared is not null && ReferenceEquals(clip, shared.Clip) && shared.FoldInput == fold &&
                buffer.Source is MemoryAudioSource or DiskPcm && ReferenceEquals(buffer.Source, shared.Source)) return shared;

            var left = mono ? 1 : 1 - Math.Max(0, clip.Pan);
            var right = mono ? 1 : 1 + Math.Min(0, clip.Pan);
            var descriptions = old?.Descriptions ?? Describe(clip.Effects);
            if (shared is not null || descriptions.Length == 0)
                return new(clip, buffer.Source, shared?.Effects ?? [], descriptions, left, right, fold);

            // Stateful voices need fresh processors. Only a normalizer needs
            // a separate dry input and preparation jobs. A custom factory can
            // return a normalizer for any description, so keep its setup order.
            if (effects is BuiltInEffectFactory && !Array.Exists(descriptions, e => e.Kind == EffectKind.Normalizer))
            {
                var processors = new IAudioProcessor[descriptions.Length];
                for (var i = 0; i < processors.Length; i++) processors[i] = effects.Create(descriptions[i], format);
                return new(clip, buffer.Source, processors, descriptions, left, right, fold);
            }

            // Capture the resolved buffer only for preparation. No waveform
            // references or additional library lookups enter the live graph.
            var input = new PreparedClip(clip, buffer.Source, [], [], left, right, fold);
            var chain = Prepare(descriptions, clip.Id, [input], mono, 1,
                source: effects is BuiltInEffectFactory ? buffer : null);
            return input with { Effects = chain, Descriptions = descriptions };
        }

        TrackInputs CompileClips(AudioTrack track, bool mono, PreparedTrack? previousTrack)
        {
            // A prepared mono voice may have been folded before its plugin
            // bake. Recheck membership per clip whenever that can change.
            if (previousTrack is not null && previousTrack.Track.Clips == track.Clips &&
                (!mono || preparedClips is null) && previousTrack.Inputs.SourcesMatch(getBuffer))
                return previousTrack.Inputs;

            var count = 0;
            foreach (var clip in track.Clips)
                if (!clip.Muted) count++;

            // Slider edits preserve the positions of almost every voice.
            // For a split or reorder fall back to an ID lookup, preserving
            // the new summation order.
            var prior = previousTrack?.Clips;
            var clips = new PreparedClip[count];
            Dictionary<Guid, PreparedClip>? byId = null;
            var index = 0;
            foreach (var clip in track.Clips)
            {
                if (clip.Muted) continue;
                PreparedClip? old = null;
                if (prior is not null)
                {
                    if (index < prior.Length && prior[index].Clip.Id == clip.Id) old = prior[index];
                    else
                    {
                        byId ??= prior.ToDictionary(c => c.Clip.Id);
                        byId.TryGetValue(clip.Id, out old);
                    }
                }

                clips[index++] = CompileClip(clip, mono, old);
            }
            return new(clips, mono);
        }

        var anySolo = project.Tracks.Any(t => t.Solo);
        var tracks = project.Tracks.Where(t => !t.Muted && (!anySolo || t.Solo)).Select(t =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mono = t.Layout == TrackChannelLayout.Mono;
            var old = previous?.ById.GetValueOrDefault(t.Id);
            var inputs = CompileClips(t, mono, old?.Mono == mono ? old : null);
            var schedule = new ClipSchedule(inputs.Clips, old?.Schedule);
            var prior = old is not null && old.Track.Effects == t.Effects ? old : null;
            var descriptions = prior?.Descriptions ?? Describe(t.Effects);
            var chain = prior is not null && BuiltInEffectFactory.CanShare(prior.Effects)
                ? prior.Effects : Prepare(descriptions, t.Id, inputs.Clips, mono, t.Volume, schedule);
            return new PreparedTrack(t, inputs, schedule, chain, descriptions,
                mono ? 1 : 1 - Math.Max(0, t.Pan), mono ? 1 : 1 + Math.Min(0, t.Pan), mono, t.Volume);
        }).ToArray();

        // A track scan reads its clips' finalized gain settings. Unknown
        // readers have no concurrency contract, so keep those plans serial.
        if ((clipScans.Count > 1 || trackScans.Count > 1) &&
            tracks.Any(t => t.Clips.Any(c => c.Source is not (MemoryAudioSource or DiskPcm))))
        {
            foreach (var job in clipScans) job(analyzer);
            foreach (var job in trackScans) job(analyzer);
        }
        else
        {
            Analyze(clipScans);
            Analyze(trackScans);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var (reservations, disk) = ScheduleStreams(tracks, previous);
        cancellationToken.ThrowIfCancellationRequested();
        return new(tracks, reservations, disk, analyses, scans);
    }

    private static (ClipSchedule Reservations, ClipSchedule Disk) ScheduleStreams(PreparedTrack[] tracks, PreparedGraph? previous)
    {
        // With no processors a failed read can simply discard the output. Otherwise
        // reserve every nonresident input, even on tracks without effects of their own.
        var needsReservation = false;
        var unchanged = previous?.Tracks.Length == tracks.Length;
        var count = 0;
        for (var i = 0; i < tracks.Length; i++)
        {
            var track = tracks[i];
            needsReservation |= track.Effects.Length != 0 || track.Inputs.HasEffects;
            count += track.Inputs.StreamingCount;
            unchanged = unchanged && ReferenceEquals(track.Inputs, previous!.Tracks[i].Inputs);
        }

        // Only built-in sources can pass the whole-track reuse check. Their
        // only nonresident reader is PageReader, so these sets coincide.
        if (unchanged)
        {
            var reused = previous!.DiskVoices.Fork();
            return (needsReservation ? reused.Fork() : new([]), reused);
        }

        var voices = new PreparedClip[count];
        var index = 0;
        var allPaged = true;
        foreach (var track in tracks)
        {
            if (track.Inputs.StreamingCount == 0) continue;
            foreach (var clip in track.Clips)
            {
                if (clip.Realtime.AlwaysResident) continue;
                voices[index++] = clip;
                allPaged &= clip.Realtime is PageReader;
            }
        }

        var disk = new ClipSchedule(allPaged ? voices : voices.Where(c => c.Realtime is PageReader).ToArray(),
            previous?.DiskVoices);
        var reservations = new ClipSchedule(needsReservation ? voices : [], allPaged ? disk : previous?.ReservableInputs);
        return (reservations, disk);
    }
}
