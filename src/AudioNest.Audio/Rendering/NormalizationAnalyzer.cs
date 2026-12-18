using static AudioNest.Audio.AudioMixer;
using AudioNest.Audio.Effects;

namespace AudioNest.Audio;

/// <summary>Preparation-only scans reuse the graph's scratch before the audio thread owns it.</summary>
internal sealed class NormalizationAnalyzer(AudioMixer mixer, long duration, CancellationToken cancellationToken)
{
    /// <summary>Scan a clip through the effects preceding its normalizer, then restore their state.</summary>
    public double AnalyzeClip(PreparedClip input, IAudioProcessor[] prefix)
    {
        Reset(prefix);
        var peak = 0d;
        try
        {
            // Scan in bounded quanta using the same source fill and effect processing as playback.
            for (long at = 0; at < input.Clip.Length;)
            {
                var frames = (int)Math.Min(QuantumFrames, input.Clip.Length - at);
                var samples = mixer.ClipScratch.AsSpan(0, frames * 2);
                cancellationToken.ThrowIfCancellationRequested();
                FillClip(input, at, samples, realtime: false, cancellationToken);
                Process(samples, prefix);
                peak = AudioBlock.Peak(samples, peak);
                at += frames;
            }
            return peak;
        }

        // Analysis must not leave delay or envelope state behind for live rendering.
        finally { Reset(prefix); }
    }

    /// <summary>Measure a track's mixed signal and effect tails before its normalizer.</summary>
    public double AnalyzeTrack(PreparedClip[] clips, ClipSchedule schedule, float volume, IAudioProcessor[] prefix,
        out long? completeEnd)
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
                var samples = mixer.TrackScratch.AsSpan(0, frames * 2);
                samples.Clear();
                cancellationToken.ThrowIfCancellationRequested();
                mixer.MixClips(schedule, at, samples, realtime: false, cancellationToken);
                AudioBlock.Scale(samples, volume);
                Process(samples, prefix);
                peak = AudioBlock.Peak(samples, peak);
                at += frames;
            }

            previousEnd = to;
        }

        try
        {
            // Render zero-input tails before skipping truly empty gaps. Sum
            // bounds for serial delays; never analyze beyond the project end.
            completeEnd = 0;
            if (clips.Length == 0) return 0;
            long tail = 0;
            foreach (var effect in prefix) tail += Math.Min(effect.TailFrames, duration - tail);
            var last = clips.Max(c => c.Clip.End);
            completeEnd = tail <= duration - last ? last + tail : null;
            long End(PreparedClip clip) => clip.Clip.End + Math.Min(tail, duration - clip.Clip.End);
            var sorted = clips.OrderBy(c => c.Clip.Start).ToArray();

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
