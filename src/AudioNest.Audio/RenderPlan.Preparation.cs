using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Audio.Effects;

namespace AudioNest.Audio;

// Control-thread-only construction. Allocations and full-source analysis never run in Render.
public sealed partial class RenderPlan
{
    /// <summary>Validate and prepare the audible graph, effect state, and normalization scans off the audio thread.</summary>
    public RenderPlan(AudioProject project, Func<Guid, AudioBuffer> getBuffer, IAudioEffectFactory? effects = null, RenderPlan? previous = null,
        bool limitOutput = true, IReadOnlySet<Guid>? preparedClips = null, bool centerMonoOutput = true)
    {
        project.Validate();

        // The render graph always emits stereo at the project's sample rate.
        Format = new PcmFormat(project.SampleRate, 2);
        Duration = project.Duration;
        _limitOutput = limitOutput;
        _preparedClips = preparedClips;
        _centerMonoOutput = centerMonoOutput;
        effects ??= new BuiltInEffectFactory();
        _builtInEffects = effects is BuiltInEffectFactory;
        _clipScratch = new float[QuantumFrames * Format.Channels];
        _trackScratch = new float[QuantumFrames * Format.Channels];

        // A normalizer depends on everything before it, not on downstream balance/effects.
        // Reuse a scan only when all of those inputs and the relevant timeline bounds match.
        double PeakFor(Guid id, bool isTrack, PreparedClip[] clips, bool mono, float volume, EffectSpec[] prefix, Func<double> scan)
        {
            // A clip scan depends on its source window and gain; a track scan also
            // depends on placement, pan, and the prepared clip effect descriptions.
            static bool SameInput(Analysis old, PreparedClip[] clips, bool mono, float volume, EffectSpec[] prefix, bool track)
            {
                if (old.Mono != mono || old.Volume != volume || old.Clips.Length != clips.Length || !old.Prefix.AsSpan().SequenceEqual(prefix))
                    return false;

                for (var i = 0; i < clips.Length; i++)
                {
                    var a = old.Clips[i];
                    var b = clips[i];

                    if (!ReferenceEquals(a.Buffer, b.Buffer) || a.Clip.SourceOffset != b.Clip.SourceOffset ||
                        a.Clip.Length != b.Clip.Length || a.Clip.Volume != b.Clip.Volume)
                        return false;

                    if (track && (a.Clip.Start != b.Clip.Start || a.Clip.Pan != b.Clip.Pan ||
                        !a.Descriptions.AsSpan().SequenceEqual(b.Descriptions)))
                        return false;
                }

                return true;
            }

            var key = (id, isTrack, prefix.Length);
            double peak;

            // Custom factories may have hidden state, so reuse analyses only for built-in effects.
            if (_builtInEffects && previous is { _builtInEffects: true } && previous.Format == Format &&
                previous._analyses.TryGetValue(key, out var old) && (!isTrack || old.Duration == Duration) &&
                SameInput(old, clips, mono, volume, prefix, isTrack))
                peak = old.Peak;
            else
            {
                NormalizationAnalysisCount++;
                peak = scan();
            }

            _analyses[key] = new(clips, mono, volume, prefix, peak, Duration);
            return peak;
        }

        // Construct effects in order; a normalizer measures only processors before it.
        (IAudioProcessor[] Processors, EffectSpec[] Descriptions) Prepare(IEnumerable<EffectSpec> chain, Func<IAudioProcessor[], EffectSpec[], double> analyze)
        {
            var processors = new List<IAudioProcessor>();
            var descriptions = EffectPackages.Active(chain).ToArray();

            foreach (var description in descriptions)
            {
                var processor = effects.Create(description, Format);
                if (processor is IPeakNormalizer normalizer)
                    normalizer.SetInputPeak(analyze(processors.ToArray(), descriptions.AsSpan(0, processors.Count).ToArray()));
                processors.Add(processor);
            }

            return (processors.ToArray(), descriptions);
        }

        // Resolve mute/solo once during preparation; the callback traverses only audible tracks/clips.
        var anySolo = project.Tracks.Any(t => t.Solo);

        _tracks = project.Tracks.Where(t => !t.Muted && (!anySolo || t.Solo)).Select(t =>
        {
            var mono = t.Layout == TrackChannelLayout.Mono;
            // Decode references and prepare each audible clip's effect chain before
            // constructing the track-level chain that depends on those clips.
            var clips = t.Clips.Where(c => !c.Muted).Select(c =>
            {
                var buffer = getBuffer(c.AssetId);
                if (buffer.Format != Format || c.SourceOffset + c.Length > buffer.FrameCount)
                    throw new InvalidDataException("Decoded audio does not match the project.");

                var chain = Prepare(c.Effects, (prefix, descriptions) => PeakFor(c.Id, false, [new PreparedClip(c, buffer, [], [], 1, 1)], mono, 1, descriptions, () => AnalyzeClip(c, buffer, mono, prefix)));

                return new PreparedClip(c, buffer, chain.Processors, chain.Descriptions, mono ? 1 : 1 - Math.Max(0, c.Pan), mono ? 1 : 1 + Math.Min(0, c.Pan));
            }).ToArray();

            var trackEffects = Prepare(t.Effects, (prefix, descriptions) => PeakFor(t.Id, true, clips, mono, t.Volume, descriptions, () => AnalyzeTrack(clips, mono, t.Volume, prefix)));

            return new PreparedTrack(t.Id, clips, trackEffects.Processors, trackEffects.Descriptions, mono ? 1 : 1 - Math.Max(0, t.Pan),
                mono ? 1 : 1 + Math.Min(0, t.Pan), mono, t.Volume);
        }).ToArray();

        // Start playback with every prepared processor at its initial state.
        Reset();
    }

    /// <summary>Accumulate the largest absolute finite sample during a normalization scan.</summary>
    private static double Peak(ReadOnlySpan<float> samples, double peak)
    {
        foreach (var sample in samples)
        {
            if (!float.IsFinite(sample)) throw new InvalidDataException("Effects produced non-finite audio. Reduce gain before normalizing.");
            peak = Math.Max(peak, Math.Abs((double)sample));
        }

        return peak;
    }

    /// <summary>Scan a clip through the effects preceding its normalizer, then restore their state.</summary>
    private double AnalyzeClip(AudioClip clip, AudioBuffer buffer, bool mono, IAudioProcessor[] prefix)
    {
        Reset(prefix);
        var peak = 0d;
        try
        {
            // Scan in bounded quanta using the same source fill and effect processing as playback.
            for (long at = 0; at < clip.Length;)
            {
                var frames = (int)Math.Min(QuantumFrames, clip.Length - at);
                var samples = _clipScratch.AsSpan(0, frames * Format.Channels);
                FillClip(clip, buffer, mono, at, samples);
                Process(samples, prefix);
                peak = Peak(samples, peak);
                at += frames;
            }
            return peak;
        }
        
        // Analysis must not leave delay or envelope state behind for live rendering.
        finally { Reset(prefix); }
    }

    /// <summary>Measure a track's mixed signal and effect tails before its normalizer.</summary>
    private double AnalyzeTrack(PreparedClip[] clips, bool mono, float volume, IAudioProcessor[] prefix)
    {
        // Analysis borrows the processors, then restores their fresh state for playback.
        void ClearState()
        {
            Reset(prefix);
            foreach (var clip in clips) Reset(clip.Effects);
        }

        ClearState();
        var peak = 0d;
        long previousEnd = 0;
        void Scan(long from, long to)
        {
            // Advance processors over an unobserved gap after any prior audible tail.
            foreach (var effect in prefix) effect.AdvanceSilence(from - previousEnd);
            for (var at = from; at < to;)
            {
                var frames = (int)Math.Min(QuantumFrames, to - at);
                var samples = _trackScratch.AsSpan(0, frames * Format.Channels);
                samples.Clear();
                MixClips(clips, mono, at, samples);
                Scale(samples, volume);
                Process(samples, prefix);
                peak = Peak(samples, peak);
                at += frames;
            }

            previousEnd = to;
        }

        try
        {
            // Render zero-input tails before skipping truly empty gaps. Sum
            // bounds for serial delays; never analyze beyond the project end.
            long tail = 0;
            foreach (var effect in prefix) tail += Math.Min(effect.TailFrames, Duration - tail);
            long End(PreparedClip clip) => clip.Clip.End + Math.Min(tail, Duration - clip.Clip.End);
            var sorted = clips.OrderBy(c => c.Clip.Start).ToArray();
            if (sorted.Length == 0) return 0;

            // Merge overlapping clip-and-tail intervals; gaps need no full render.
            var from = sorted[0].Clip.Start;
            var to = End(sorted[0]);
            foreach (var clip in sorted.Skip(1))
            {
                if (clip.Clip.Start <= to) to = Math.Max(to, End(clip));
                else
                {
                    Scan(from, to);
                    from = clip.Clip.Start;
                    to = End(clip);
                }
            }

            Scan(from, to);
            return peak;
        }
        // Clear both track and clip processors before handing the graph to playback.
        finally { ClearState(); }
    }
}
