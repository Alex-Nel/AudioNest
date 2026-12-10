using AudioNest.Domain;
using AudioNest.Hardware;
using AudioNest.Audio.Effects;

namespace AudioNest.Audio;

/// <summary>
/// Prepared audio-thread-owned graph. No domain editing, I/O, locks, or allocations
/// in Render. Sample buffers may be shared; processor state and scratch space may not.
/// Construction and normalization scans live in RenderPlan.Preparation.cs.
/// </summary>
public sealed partial class RenderPlan
{
    private const int QuantumFrames = 1024;
    private readonly PreparedTrack[] _tracks;
    private readonly float[] _clipScratch;
    private readonly float[] _trackScratch;
    private sealed record PreparedClip(AudioClip Clip, AudioBuffer Buffer, IAudioProcessor[] Effects, EffectSpec[] Descriptions, float Left, float Right);
    private sealed record PreparedTrack(Guid Id, PreparedClip[] Clips, IAudioProcessor[] Effects, EffectSpec[] Descriptions, float Left, float Right, bool Mono, float Volume);
    private long? _nextFrame;
    private readonly bool _builtInEffects;
    private readonly bool _limitOutput;
    private readonly IReadOnlySet<Guid>? _preparedClips;
    private readonly bool _centerMonoOutput;
    private readonly Dictionary<(Guid Id, bool Track, int Slot), Analysis> _analyses = [];
    private sealed record Analysis(PreparedClip[] Clips, bool Mono, float Volume, EffectSpec[] Prefix, double Peak, long Duration);
    public int NormalizationAnalysisCount { get; private set; }

    public PcmFormat Format { get; }
    public long Duration { get; }

    /// <summary>Mix a timeline range into interleaved stereo samples without callback allocations.</summary>
    public void Render(long start, Span<float> output)
    {
        output.Clear();
        // A discontinuous render needs fresh effect envelopes rather than stale delay state.
        if (_nextFrame is { } expected && expected != start) Reset();
        var totalFrames = output.Length / Format.Channels;

        // The device may request any block size; bounded slices reuse the prepared scratch arrays.
        for (var offset = 0; offset < totalFrames; offset += QuantumFrames)
        {
            var frames = Math.Min(QuantumFrames, totalFrames - offset);
            var block = output.Slice(offset * Format.Channels, frames * Format.Channels);
            var blockStart = start + offset;

            // Each audible track is rendered into reusable scratch space, then summed
            // into the output with the track's channel balance.
            foreach (var track in _tracks)
            {
                var trackSamples = _trackScratch.AsSpan(0, block.Length);
                trackSamples.Clear();
                MixClips(track.Clips, track.Mono, blockStart, trackSamples);
                Scale(trackSamples, track.Volume);
                Process(trackSamples, track.Effects);
                // A mono track is centered after its effects have processed both channels.
                if (track.Mono && _centerMonoOutput)
                    for (var i = 0; i < trackSamples.Length; i += 2)
                        trackSamples[i] = trackSamples[i + 1] = trackSamples[i] * 0.5f + trackSamples[i + 1] * 0.5f;
                for (var i = 0; i < block.Length; i++)
                    block[i] += trackSamples[i] * (i % 2 == 0 ? track.Left : track.Right);
            }

            // A final safety ceiling is shared by live output and export.
            for (var i = 0; i < block.Length; i++)
                block[i] = blockStart + i / Format.Channels >= Duration ? 0 : _limitOutput ? Math.Clamp(block[i], -1f, 1f) : block[i];
        }

        // Remember the expected next block so continuous rendering retains processor state.
        _nextFrame = start <= long.MaxValue - totalFrames ? start + totalFrames : null;
    }

    /// <summary>Copy the clip's source window into scratch, applying its gain and optional mono fold.</summary>
    private void FillClip(AudioClip clip, AudioBuffer buffer, bool mono, long offset, Span<float> samples)
    {
        // Plugin-prepared clips already include mono folding and clip gain.
        mono &= _preparedClips?.Contains(clip.Id) != true;
        for (var i = 0; i < samples.Length; i++)
        {
            var frame = clip.SourceOffset + offset + i / Format.Channels;
            var sample = mono ? buffer.Sample(frame, 0) * 0.5f + buffer.Sample(frame, 1) * 0.5f : buffer.Sample(frame, i % Format.Channels);
            samples[i] = sample * clip.Volume;
        }
    }

    /// <summary>Render only clips overlapping this block and accumulate their balanced samples.</summary>
    private void MixClips(PreparedClip[] clips, bool mono, long start, Span<float> samples)
    {
        var frames = samples.Length / Format.Channels;
        foreach (var clip in clips)
        {
            // Only the overlap between this render block and the clip contributes samples.
            var from = Math.Max(start, clip.Clip.Start);
            var to = Math.Min(start + frames, clip.Clip.End);
            if (from >= to) continue;

            var scratch = _clipScratch.AsSpan(0, (int)(to - from) * Format.Channels);
            FillClip(clip.Clip, clip.Buffer, mono, from - clip.Clip.Start, scratch);
            Process(scratch, clip.Effects);

            var destination = (int)(from - start) * Format.Channels;
            for (var i = 0; i < scratch.Length; i++)
                samples[destination + i] += scratch[i] * (i % 2 == 0 ? clip.Left : clip.Right);
        }
    }

    /// <summary>Multiply an interleaved block by a single volume gain.</summary>
    private static void Scale(Span<float> samples, float gain)
    {
        for (var i = 0; i < samples.Length; i++) samples[i] *= gain;
    }

    /// <summary>Clear all processor state in an effect chain.</summary>
    private static void Reset(IAudioProcessor[] chain)
    {
        foreach (var processor in chain) processor.Reset();
    }

    /// <summary>Process a block through an ordered effect chain.</summary>
    private static void Process(Span<float> samples, IAudioProcessor[] effects)
    {
        foreach (var effect in effects) effect.Process(samples);
    }

    /// <summary>Audio-thread-only handoff. Preserve envelopes of unchanged effect
    /// records; new/edited/bypassed effects intentionally start with fresh state.</summary>
    public void AdoptStateFrom(RenderPlan previous)
    {
        // Match effects by their immutable description object, not just their slot:
        // an inserted or changed effect should start with fresh state.
        static void Transfer(IAudioProcessor[] next, EffectSpec[] descriptions, IAudioProcessor[] old, EffectSpec[] oldDescriptions)
        {
            for (var i = 0; i < next.Length; i++)
                for (var j = 0; j < old.Length; j++)
                    if (ReferenceEquals(descriptions[i], oldDescriptions[j]))
                    {
                        next[i].CopyStateFrom(old[j]);
                        break;
                    }
        }

        // Only matching tracks and clip IDs can safely inherit processor state.
        foreach (var track in _tracks)
            foreach (var oldTrack in previous._tracks)
            {
                if (track.Id != oldTrack.Id || track.Mono != oldTrack.Mono) continue;
                Transfer(track.Effects, track.Descriptions, oldTrack.Effects, oldTrack.Descriptions);
                foreach (var clip in track.Clips)
                    foreach (var oldClip in oldTrack.Clips)
                        if (clip.Clip.Id == oldClip.Clip.Id)
                            Transfer(clip.Effects, clip.Descriptions, oldClip.Effects, oldClip.Descriptions);
                break;
            }
    }

    /// <summary>Forget sequential-render tracking and reset all track and clip processors.</summary>
    public void Reset()
    {
        _nextFrame = null;
        foreach (var track in _tracks)
        {
            foreach (var effect in track.Effects) effect.Reset();
            foreach (var clip in track.Clips)
                foreach (var effect in clip.Effects) effect.Reset();
        }
    }
}
