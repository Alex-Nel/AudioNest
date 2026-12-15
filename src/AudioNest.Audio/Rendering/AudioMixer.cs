using AudioNest.Audio.Effects;

namespace AudioNest.Audio;

/// <summary>Stereo block mixer shared by playback, analysis, plugin preparation and export.</summary>
internal sealed class AudioMixer(bool limitOutput, bool centerMonoOutput)
{
    internal const int QuantumFrames = AudioBlock.Frames;
    internal float[] ClipScratch { get; } = new float[QuantumFrames * 2];
    internal float[] TrackScratch { get; } = new float[QuantumFrames * 2];

    public bool Mix(PreparedTrack[] tracks, long start, Span<float> block, long duration, bool realtime,
        CancellationToken cancellationToken)
    {
        if (!realtime) cancellationToken.ThrowIfCancellationRequested();
        var samples = TrackScratch.AsSpan(0, block.Length);
        foreach (var track in tracks)
        {
            samples.Clear();
            if (!MixClips(track.Clips, start, samples, realtime, cancellationToken)) return false;
            AudioBlock.Scale(samples, track.Volume);
            Process(samples, track.Effects);
            if (track.Mono && centerMonoOutput) AudioBlock.FoldMono(samples);
            Add(samples, block, track.Left, track.Right);
        }
        for (var i = 0; i < block.Length; i++)
            block[i] = start + i / 2 >= duration ? 0 : limitOutput ? Math.Clamp(block[i], -1f, 1f) : block[i];
        return true;
    }

    internal bool MixClips(PreparedClip[] clips, long start, Span<float> samples, bool realtime,
        CancellationToken cancellationToken)
    {
        var frames = samples.Length / 2;
        foreach (var clip in clips)
        {
            var from = Math.Max(start, clip.Clip.Start);
            var to = Math.Min(start + frames, clip.Clip.End);
            if (from >= to) continue;
            var scratch = ClipScratch.AsSpan(0, (int)(to - from) * 2);
            if (!FillClip(clip, from - clip.Clip.Start, scratch, realtime, cancellationToken)) return false;
            Process(scratch, clip.Effects);
            Add(scratch, samples[((int)(from - start) * 2)..], clip.Left, clip.Right);
        }
        return true;
    }

    internal static bool FillClip(PreparedClip input, long offset, Span<float> samples, bool realtime,
        CancellationToken cancellationToken)
    {
        var clip = input.Clip;
        var from = clip.SourceOffset + offset;
        if (realtime)
        {
            if (!input.Realtime.TryRead(from, samples)) return false;
        }
        else input.Offline.Read(from, samples, cancellationToken);

        AudioBlock.ApplyClipInput(samples, input.FoldInput, clip.Volume);
        return true;
    }

    private static void Add(ReadOnlySpan<float> source, Span<float> destination, float left, float right)
    {
        for (var i = 0; i < source.Length; i += 2)
        {
            destination[i] += source[i] * left;
            destination[i + 1] += source[i + 1] * right;
        }
    }

    internal static void Reset(IAudioProcessor[] chain)
    {
        foreach (var processor in chain) processor.Reset();
    }

    internal static void Process(Span<float> samples, IAudioProcessor[] effects)
    {
        foreach (var effect in effects) effect.Process(samples);
    }
}
