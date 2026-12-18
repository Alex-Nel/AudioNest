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

        double PeakFor(Guid id, PreparedClip[] clips, bool mono, float volume, EffectSpec[] prefix,
            IAudioProcessor[] processors, ClipSchedule? schedule = null)
        {
            var track = schedule is not null;
            var key = (id, track, prefix.Length);
            // A custom factory may have hidden state. Neither consume nor publish reusable results for it.
            if (effects is BuiltInEffectFactory && previous is not null &&
                previous.Analyses.TryGetValue(key, out var old) && old.Matches(clips, mono, volume, prefix, track, duration))
            {
                analyses[key] = new(clips, mono, volume, prefix, old.Peak, duration, old.CompleteEnd);
                return old.Peak;
            }
            scans++;
            long? completeEnd = null;
            var peak = schedule is null ? analyzer.AnalyzeClip(clips[0], processors) :
                analyzer.AnalyzeTrack(clips, schedule, volume, processors, out completeEnd);
            if (effects is BuiltInEffectFactory) analyses[key] = new(clips, mono, volume, prefix, peak, duration, completeEnd);
            return peak;
        }

        (IAudioProcessor[] Processors, EffectSpec[] Descriptions) Prepare(IEnumerable<EffectSpec> chain,
            Func<IAudioProcessor[], EffectSpec[], double> analyze)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var descriptions = EffectPackages.Active(chain).ToArray();
            var processors = new IAudioProcessor[descriptions.Length];
            for (var i = 0; i < descriptions.Length; i++)
            {
                var processor = effects.Create(descriptions[i], format);
                if (processor is IPeakNormalizer normalizer)
                    normalizer.SetInputPeak(analyze(processors[..i], descriptions[..i]));
                processors[i] = processor;
            }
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
            var chain = Prepare(clip.Effects, (prefix, descriptions) => PeakFor(clip.Id,
                [input], mono, 1, descriptions, prefix));
            return input with { Effects = chain.Processors, Descriptions = chain.Descriptions };
        }

        var anySolo = project.Tracks.Any(t => t.Solo);
        var tracks = project.Tracks.Where(t => !t.Muted && (!anySolo || t.Solo)).Select(t =>
        {
            var mono = t.Layout == TrackChannelLayout.Mono;
            var clips = t.Clips.Where(c => !c.Muted).Select(c => CompileClip(c, mono)).ToArray();
            var schedule = new ClipSchedule(clips);
            var chain = Prepare(t.Effects, (prefix, descriptions) => PeakFor(t.Id, clips, mono,
                t.Volume, descriptions, prefix, schedule));
            return new PreparedTrack(t.Id, clips, schedule, chain.Processors, chain.Descriptions,
                mono ? 1 : 1 - Math.Max(0, t.Pan), mono ? 1 : 1 + Math.Min(0, t.Pan), mono, t.Volume);
        }).ToArray();

        // With no processors a failed read can simply discard the output. Otherwise
        // reserve every nonresident input, even on tracks without effects of their own.
        var needsReservation = tracks.Any(t => t.Effects.Length != 0 || t.Clips.Any(c => c.Effects.Length != 0));
        PreparedClip[] inputs = needsReservation
            ? tracks.SelectMany(t => t.Clips).Where(c => !c.Realtime.AlwaysResident).ToArray() : [];
        cancellationToken.ThrowIfCancellationRequested();
        return new(tracks, new(inputs), analyses, scans);
    }
}
