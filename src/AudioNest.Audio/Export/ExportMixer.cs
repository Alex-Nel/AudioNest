using AudioNest.Domain;

namespace AudioNest.Audio;

// Parallelize one level at a time. Each lane owns a complete export block,
// but stateful processors still see the same chronological 1024-frame calls.
internal sealed class ExportMixer
{
    private readonly PreparedTrack[] _tracks;
    private readonly AudioMixer _mixer;
    private const int BlockSamples = AudioExporter.BlockFrames * 2;
    private readonly int _width;
    private readonly bool _parallelTracks;
    private readonly PreparedTrack[] _active;

    private ExportMixer(PreparedTrack[] tracks, AudioMixer mixer, bool parallelTracks)
    {
        _tracks = tracks;
        _mixer = mixer;
        _parallelTracks = parallelTracks;
        _active = parallelTracks ? new PreparedTrack[tracks.Length] : [];
        _width = Math.Min(OfflineWork.Width, parallelTracks ? tracks.Length : tracks.Max(t => t.Clips.Length));
    }

    internal static ExportMixer? Create(PreparedTrack[] tracks, AudioMixer mixer)
    {
        // Copying plain PCM or applying gains seldom pays for a worker dispatch.
        static bool Heavy(EffectSpec[] chain) => chain.Any(e => e.Kind is EffectKind.NoiseReduction
            or EffectKind.Reverb or EffectKind.Compressor or EffectKind.Limiter or EffectKind.Distortion);

        if (OfflineWork.Width == 1) return null;
        var busy = 0;
        var multipleClips = false;
        foreach (var track in tracks)
        {
            if (track.Clips.Any(c => c.Source is not (MemoryAudioSource or DiskPcm))) return null;
            var count = track.Clips.Count(c => Heavy(c.Descriptions));
            if (count > 0 || Heavy(track.Descriptions)) busy++;
            multipleClips |= count > 1;
        }
        return busy > 1 || multipleClips ? new(tracks, mixer, busy > 1) : null;
    }

    internal void Render(long start, Span<float> output, long duration, CancellationToken token)
    {
        output.Clear();
        var length = output.Length;
        // Workers only borrow disjoint regions until Run joins them. No
        // per-lane mixer or scratch array survives this export block.
        using var rental = new OfflineScratch(_width * BlockSamples);
        var blocks = rental.Buffer;
        if (_parallelTracks)
        {
            // Avoid dispatching empty tracks, but keep advancing recovering
            // envelopes and rendering delay tails in their original order.
            var active = 0;
            foreach (var track in _tracks)
                if (!AudioMixer.CanSkipSilence(track.Effects) || !track.Schedule.Overlapping(start, start + length / 2).IsEmpty)
                    _active[active++] = track;
            using var scratch = new OfflineScratch(_width * AudioBlock.Frames * 2);
            var clipBuffers = scratch.Buffer;
            for (var at = 0; at < active; at += _width)
            {
                var count = Math.Min(_width, active - at);
                OfflineWork.Run(count, lane =>
                {
                    var track = _active[at + lane];
                    var block = blocks.AsSpan(lane * BlockSamples, length);
                    var clipScratch = clipBuffers.AsSpan(lane * AudioBlock.Frames * 2, AudioBlock.Frames * 2);
                    block.Clear();
                    for (var i = 0; i < length; i += AudioBlock.Frames * 2)
                    {
                        token.ThrowIfCancellationRequested();
                        var slice = block.Slice(i, Math.Min(AudioBlock.Frames * 2, length - i));
                        var from = start + i / 2;
                        var matches = track.Schedule.Overlapping(from, from + slice.Length / 2);
                        if (matches.IsEmpty && AudioMixer.CanSkipSilence(track.Effects)) continue;
                        AudioMixer.MixActive(track.Schedule, matches, from, slice, clipScratch, false, token);
                        _mixer.FinishTrack(track, slice);
                    }
                }, token);

                // Floating-point addition is order dependent. Only the caller sums.
                for (var lane = 0; lane < count; lane++)
                {
                    var track = _active[at + lane];
                    AudioMixer.Add(blocks.AsSpan(lane * BlockSamples, length), output, track.Left, track.Right);
                }
            }
        }
        else
        {
            using var mix = new OfflineScratch(BlockSamples);
            foreach (var track in _tracks)
                MixClips(track, start, output, mix.Samples[..length], blocks, token);
        }
        _mixer.FinishOutput(output, start, duration);
    }

    private void MixClips(PreparedTrack track, long start, Span<float> output, Span<float> mix,
        float[] blocks, CancellationToken token)
    {
        var end = start + output.Length / 2;
        var schedule = track.Schedule;
        var active = schedule.Overlapping(start, end).Length;
        if (active == 0 && AudioMixer.CanSkipSilence(track.Effects)) return;
        mix.Clear();
        if (active > 1) MixOverlaps(schedule, active, start, end, mix, blocks, token);
        for (var i = 0; i < mix.Length; i += AudioBlock.Frames * 2)
        {
            var slice = mix.Slice(i, Math.Min(AudioBlock.Frames * 2, mix.Length - i));
            if (active == 1) _mixer.MixClips(schedule, start + i / 2, slice, false, token);
            _mixer.FinishTrack(track, slice);
        }
        AudioMixer.Add(mix, output, track.Left, track.Right);
    }

    private void MixOverlaps(ClipSchedule schedule, int active, long start, long end, Span<float> mix,
        float[] blocks, CancellationToken token)
    {
        // Dispatch once per export block, preserving the original quantum
        // boundaries even for a clip beginning partway through a quantum.
        for (var at = 0; at < active; at += _width)
        {
            var count = Math.Min(_width, active - at);
            OfflineWork.Run(count, lane =>
            {
                var clip = schedule.Match(at + lane);
                var from = Math.Max(start, clip.Clip.Start);
                var to = Math.Min(end, clip.Clip.End);
                for (var frame = from; frame < to;)
                {
                    token.ThrowIfCancellationRequested();
                    var remaining = AudioBlock.Frames - (frame - start) % AudioBlock.Frames;
                    var frames = (int)Math.Min(remaining, to - frame);
                    var samples = blocks.AsSpan(lane * BlockSamples + (int)(frame - from) * 2, frames * 2);
                    AudioMixer.FillClip(clip, frame - clip.Clip.Start, samples, false, token);
                    AudioMixer.Process(samples, clip.Effects);
                    frame += frames;
                }
            }, token);
            for (var lane = 0; lane < count; lane++)
            {
                var clip = schedule.Match(at + lane);
                var from = Math.Max(start, clip.Clip.Start);
                var to = Math.Min(end, clip.Clip.End);
                AudioMixer.Add(blocks.AsSpan(lane * BlockSamples, (int)(to - from) * 2),
                    mix[((int)(from - start) * 2)..], clip.Left, clip.Right);
            }
        }
    }
}
