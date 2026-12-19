using AudioNest.Audio.Effects;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>Compile on the control thread or a preparation worker. No builder survives publication.</summary>
internal static class RenderPlanBuilder
{
    public static PreparedGraph Build(AudioProject project, Func<Guid, AudioBuffer> getBuffer,
        IAudioEffectFactory effects, AudioMixer mixer, PreparedGraph? previous, IReadOnlySet<Guid>? preparedClips,
        CancellationToken cancellationToken)
    {
        var duration = project.Duration;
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

        (IAudioProcessor[] Processors, EffectSpec[] Descriptions) Prepare(IEnumerable<EffectSpec> chain,
            Guid id, PreparedClip[] clips, bool mono, float volume, ClipSchedule? schedule = null, AudioBuffer? source = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var descriptions = EffectPackages.Active(chain).ToArray();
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
            return (processors, descriptions);
        }

        PreparedClip CompileClip(AudioClip clip, bool mono)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var buffer = getBuffer(clip.AssetId);
            if (buffer.Format != format || clip.SourceOffset + clip.Length > buffer.FrameCount)
                throw new InvalidDataException("Decoded audio does not match the project.");
            var input = new PreparedClip(clip, buffer.Source, [], [],
                mono ? 1 : 1 - Math.Max(0, clip.Pan), mono ? 1 : 1 + Math.Min(0, clip.Pan),
                mono && preparedClips?.Contains(clip.Id) != true);
            if (clip.Effects.IsEmpty) return input;

            // Capture the resolved buffer only for preparation. No waveform
            // references or additional library lookups enter the live graph.
            var chain = Prepare(clip.Effects, clip.Id, [input], mono, 1,
                source: effects is BuiltInEffectFactory ? buffer : null);
            return input with { Effects = chain.Processors, Descriptions = chain.Descriptions };
        }

        var anySolo = project.Tracks.Any(t => t.Solo);
        var tracks = project.Tracks.Where(t => !t.Muted && (!anySolo || t.Solo)).Select(t =>
        {
            var mono = t.Layout == TrackChannelLayout.Mono;
            var clips = t.Clips.Where(c => !c.Muted).Select(c => CompileClip(c, mono)).ToArray();
            var schedule = new ClipSchedule(clips);
            var chain = Prepare(t.Effects, t.Id, clips, mono, t.Volume, schedule);
            return new PreparedTrack(t.Id, clips, schedule, chain.Processors, chain.Descriptions,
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

        // With no processors a failed read can simply discard the output. Otherwise
        // reserve every nonresident input, even on tracks without effects of their own.
        var needsReservation = tracks.Any(t => t.Effects.Length != 0 || t.Clips.Any(c => c.Effects.Length != 0));
        PreparedClip[] inputs = needsReservation
            ? tracks.SelectMany(t => t.Clips).Where(c => !c.Realtime.AlwaysResident).ToArray() : [];
        cancellationToken.ThrowIfCancellationRequested();
        return new(tracks, new(inputs), analyses, scans);
    }
}
