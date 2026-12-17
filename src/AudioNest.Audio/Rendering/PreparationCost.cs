using AudioNest.Domain;

namespace AudioNest.Audio;

// Control-thread prediction only. Actual preparation always validates the cache
// again, including after a preview, a source replacement or a registry refresh.
internal static class PreparationCost
{
    public static bool NeedsWorker(AudioProject project, RenderPlan? current, long limit, Func<Guid, AudioBuffer> resolve)
    {
        if (current?.Format.SampleRate != project.SampleRate) current = null;
        long? duration = null;
        bool? currentBakes = null;
        foreach (var track in project.Tracks)
        {
            if (!track.Effects.IsEmpty && RequiresScan(track, null, duration ??= project.Duration) &&
                (duration > limit || track.Clips.Any(c => resolve(c.AssetId).IsDiskBacked))) return true;
            foreach (var clip in track.Clips)
            {
                if (clip.Muted || clip.Effects.IsEmpty) continue;
                if ((clip.Length > limit || resolve(clip.AssetId).IsDiskBacked) &&
                    RequiresScan(track, clip, clip.Length)) return true;
            }
        }
        return false;

        bool RequiresScan(AudioTrack track, AudioClip? clip, long frames)
        {
            var chain = EffectPackages.Active(clip?.Effects ?? track.Effects).ToArray();
            if (chain.Any(e => e.Kind == EffectKind.Plugin))
            {
                if (current?.PluginCache is not { } cache) return true;
                currentBakes ??= cache.HasCurrentBakes;
                return !currentBakes.Value || !cache.CanReuse(track, clip, project.SampleRate, frames, resolve);
            }
            for (var slot = 0; slot < chain.Length; slot++)
            {
                if (chain[slot].Kind != EffectKind.Normalizer) continue;
                var key = (clip?.Id ?? track.Id, clip is null, slot);
                if (current is null || !current.Analyses.TryGetValue(key, out var old) ||
                    old.Mono != (track.Layout == TrackChannelLayout.Mono) ||
                    !old.Prefix.AsSpan().SequenceEqual(chain.AsSpan(0, slot))) return true;
                if (clip is not null)
                {
                    if (!Matches(old.Clips[0], clip, old.Mono)) return true;
                    continue;
                }
                if (old.Volume != track.Volume || old.Duration != frames) return true;
                var index = 0;
                foreach (var input in track.Clips)
                {
                    if (input.Muted) continue;
                    if (index >= old.Clips.Length) return true;
                    var previous = old.Clips[index++];
                    if (!Matches(previous, input, old.Mono) || input.Start != previous.Clip.Start ||
                        input.Pan != previous.Clip.Pan ||
                        !EffectPackages.Active(input.Effects).SequenceEqual(previous.Descriptions)) return true;
                }
                if (index != old.Clips.Length) return true;
            }
            return false;
        }

        bool Matches(PreparedClip previous, AudioClip input, bool mono) =>
            previous.FoldInput == mono && previous.Clip.Volume == input.Volume &&
            previous.Clip.Length == input.Length && previous.Clip.SourceOffset == input.SourceOffset &&
            ReferenceEquals(previous.Source, resolve(input.AssetId).Source);
    }
}
