using AudioNest.Domain;

namespace AudioNest.Audio;

// Parallelize one level at a time. Each lane owns a complete export block,
// but stateful processors still see the same chronological 1024-frame calls.
internal sealed class ExportMixer
{
    private readonly PreparedTrack[] _tracks;
    private readonly AudioMixer _mixer;
    private readonly AudioMixer[] _lanes;
    private readonly float[][] _blocks;
    private readonly bool _parallelTracks;
    private readonly PreparedTrack[] _active;

    private ExportMixer(PreparedTrack[] tracks, AudioMixer mixer, bool parallelTracks)
    {
        _tracks = tracks;
        _mixer = mixer;
        _parallelTracks = parallelTracks;
        _active = parallelTracks ? new PreparedTrack[tracks.Length] : [];
        _lanes = new AudioMixer[OfflineWork.Width];
        _blocks = new float[OfflineWork.Width][];
        for (var i = 0; i < _lanes.Length; i++)
        {
            _lanes[i] = new(false, false);
            _blocks[i] = new float[AudioExporter.BlockFrames * 2];
        }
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
        if (_parallelTracks)
        {
            // Do not dispatch silent tracks in sparse projects. A track chain
            // must still advance through silence for envelopes and delay tails.
            var active = 0;
            foreach (var track in _tracks)
                if (track.Effects.Length != 0 || !track.Schedule.Overlapping(start, start + length / 2).IsEmpty)
                    _active[active++] = track;
            for (var at = 0; at < active; at += _lanes.Length)
            {
                var count = Math.Min(_lanes.Length, active - at);
                OfflineWork.Run(count, lane =>
                {
                    var track = _active[at + lane];
                    var block = _blocks[lane].AsSpan(0, length);
                    block.Clear();
                    for (var i = 0; i < length; i += AudioBlock.Frames * 2)
                    {
                        token.ThrowIfCancellationRequested();
                        var slice = block.Slice(i, Math.Min(AudioBlock.Frames * 2, length - i));
                        _lanes[lane].MixClips(track.Schedule, start + i / 2, slice, false, token);
                        _mixer.FinishTrack(track, slice);
                    }
                }, token);

                // Floating-point addition is order dependent. Only the caller sums.
                for (var lane = 0; lane < count; lane++)
                {
                    var track = _active[at + lane];
                    AudioMixer.Add(_blocks[lane].AsSpan(0, length), output, track.Left, track.Right);
                }
            }
        }
        else
        {
            foreach (var track in _tracks)
            {
                for (var i = 0; i < length; i += AudioBlock.Frames * 2)
                    MixClips(track, start + i / 2, output.Slice(i, Math.Min(AudioBlock.Frames * 2, length - i)), token);
            }
        }
        _mixer.FinishOutput(output, start, duration);
    }

    private void MixClips(PreparedTrack track, long start, Span<float> output, CancellationToken token)
    {
        var end = start + output.Length / 2;
        var schedule = track.Schedule;
        var active = schedule.Overlapping(start, end).Length;
        if (active == 0 && track.Effects.Length == 0) return;
        var mix = _mixer.TrackScratch.AsSpan(0, output.Length);
        mix.Clear();
        if (active == 1)
            _mixer.MixClips(schedule, start, mix, false, token);
        else if (active > 1)
            MixOverlaps(schedule, active, start, end, mix, token);
        _mixer.FinishTrack(track, mix);
        AudioMixer.Add(mix, output, track.Left, track.Right);
    }

    private void MixOverlaps(ClipSchedule schedule, int active, long start, long end, Span<float> mix, CancellationToken token)
    {
        for (var at = 0; at < active; at += _lanes.Length)
        {
            var count = Math.Min(_lanes.Length, active - at);
            OfflineWork.Run(count, lane =>
            {
                var clip = schedule.Match(at + lane);
                var from = Math.Max(start, clip.Clip.Start);
                var to = Math.Min(end, clip.Clip.End);
                var samples = _blocks[lane].AsSpan(0, (int)(to - from) * 2);
                AudioMixer.FillClip(clip, from - clip.Clip.Start, samples, false, token);
                AudioMixer.Process(samples, clip.Effects);
            }, token);
            for (var lane = 0; lane < count; lane++)
            {
                var clip = schedule.Match(at + lane);
                var from = Math.Max(start, clip.Clip.Start);
                var to = Math.Min(end, clip.Clip.End);
                AudioMixer.Add(_blocks[lane].AsSpan(0, (int)(to - from) * 2),
                    mix[((int)(from - start) * 2)..], clip.Left, clip.Right);
            }
        }
    }
}
