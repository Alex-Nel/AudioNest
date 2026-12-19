using AudioNest.Audio.Effects;
using System.Numerics;
using System.Runtime.InteropServices;

namespace AudioNest.Audio;

/// <summary>Stereo block mixer shared by playback, analysis, plugin preparation and export.</summary>
internal sealed class AudioMixer(bool limitOutput, bool centerMonoOutput)
{
    internal const int QuantumFrames = AudioBlock.Frames;
    internal PageBinding Binding { get; } = new();
    internal float[] ClipScratch { get; } = new float[QuantumFrames * 2];
    internal float[] TrackScratch { get; } = new float[QuantumFrames * 2];

    public bool Mix(PreparedTrack[] tracks, long start, Span<float> block, long duration, bool realtime,
        CancellationToken cancellationToken)
    {
        if (!realtime) cancellationToken.ThrowIfCancellationRequested();
        var samples = TrackScratch.AsSpan(0, block.Length);
        foreach (var track in tracks)
        {
            var active = track.Schedule.Overlapping(start, start + block.Length / 2);
            if (active.IsEmpty && CanSkipSilence(track.Effects)) continue;
            samples.Clear();
            if (!MixActive(track.Schedule, active, start, samples, ClipScratch, realtime ? Binding : null, cancellationToken)) return false;
            FinishTrack(track, samples);
            Add(samples, block, track.Left, track.Right);
        }
        FinishOutput(block, start, duration);
        return true;
    }

    internal void FinishTrack(PreparedTrack track, Span<float> samples)
    {
        AudioBlock.Scale(samples, track.Volume);
        Process(samples, track.Effects);
        if (track.Mono && centerMonoOutput) AudioBlock.FoldMono(samples);
    }

    internal void FinishOutput(Span<float> block, long start, long duration)
    {
        if (start >= duration) { block.Clear(); return; }
        if (duration - start < block.Length / 2)
        {
            var count = (int)(duration - start) * 2;
            block[count..].Clear();
            block = block[..count];
        }
        if (limitOutput) AudioBlock.Clip(block, 1);
    }

    internal bool MixClips(ClipSchedule clips, long start, Span<float> samples,
        CancellationToken cancellationToken) =>
        MixActive(clips, clips.Overlapping(start, start + samples.Length / 2), start, samples, ClipScratch, null, cancellationToken);

    internal static bool MixActive(ClipSchedule clips, ReadOnlySpan<int> active, long start, Span<float> samples,
        Span<float> clipScratch, PageBinding? realtime, CancellationToken cancellationToken)
    {
        var frames = samples.Length / 2;
        foreach (var index in active)
        {
            var clip = clips[index];
            var from = Math.Max(start, clip.Clip.Start);
            var to = Math.Min(start + frames, clip.Clip.End);
            if (from >= to) continue;
            var scratch = clipScratch[..((int)(to - from) * 2)];
            if (!FillClip(clip, from - clip.Clip.Start, scratch, realtime, cancellationToken)) return false;
            Process(scratch, clip.Effects);
            Add(scratch, samples[((int)(from - start) * 2)..], clip.Left, clip.Right);
        }
        return true;
    }

    internal static bool FillClip(PreparedClip input, long offset, Span<float> samples, PageBinding? realtime,
        CancellationToken cancellationToken)
    {
        var clip = input.Clip;
        var from = clip.SourceOffset + offset;
        if (realtime is not null)
        {
            if (!realtime.TryRead(input.Realtime, from, samples)) return false;
        }
        else input.Offline.Read(from, samples, cancellationToken);

        AudioBlock.ApplyClipInput(samples, input.FoldInput, clip.Volume);
        return true;
    }

    internal static void Add(ReadOnlySpan<float> source, Span<float> destination, float left, float right)
    {
        if (Vector.IsHardwareAccelerated && source.Length >= Vector<float>.Count)
        {
            var input = MemoryMarshal.Cast<float, Vector<float>>(source);
            var output = MemoryMarshal.Cast<float, Vector<float>>(destination);
            // Broadcast the two channel gains as one pair, without folding
            // multiplication into addition (the scalar rounding order matters).
            var pair = new Vector2(left, right);
            var gain = Vector.AsVectorSingle(new Vector<long>(System.Runtime.CompilerServices.Unsafe.BitCast<Vector2, long>(pair)));
            for (var i = 0; i < input.Length; i++) output[i] += input[i] * gain;
            var processed = input.Length * Vector<float>.Count;
            source = source[processed..];
            destination = destination[processed..];
        }
        for (var i = 0; i < source.Length; i += 2)
        {
            destination[i] += source[i] * left;
            destination[i + 1] += source[i + 1] * right;
        }
    }

    // Inspect the whole chain before skipping a timeline gap. An upstream
    // delay can still excite a downstream processor that has already settled.
    internal static bool CanSkipSilence(IAudioProcessor[] chain)
    {
        foreach (var effect in chain)
            if (!effect.CanSkipSilence) return false;
        return true;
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
