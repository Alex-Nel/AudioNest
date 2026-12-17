using System.Collections.Immutable;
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
        var anySolo = project.Tracks.Any(t => t.Solo);
        foreach (var track in project.Tracks)
        {
            var audible = !track.Muted && (!anySolo || track.Solo);
            var scanTrack = MayScan(track.Effects);
            var bakeTrack = scanTrack && EffectPackages.RequiresBake(track.Effects);
            if (bakeTrack && CanReuseBake(track, null, duration ??= project.Duration)) continue;
            if (scanTrack && (audible || bakeTrack) &&
                ExceedsBudget(track, null, duration ??= project.Duration, bakeTrack)) return true;

            foreach (var clip in track.Clips)
            {
                if (clip.Muted || !MayScan(clip.Effects)) continue;
                var bakeClip = EffectPackages.RequiresBake(clip.Effects);
                if (bakeClip && CanReuseBake(track, clip, clip.Length)) continue;
                if ((audible || bakeTrack || bakeClip) && ExceedsBudget(track, clip, clip.Length, bakeClip)) return true;
            }
        }
        return false;

        // Most mixer edits involve only live built-ins. Avoid flattening or
        // allocating a chain for them on every slider movement.
        static bool MayScan(ImmutableArray<EffectSpec> effects)
        {
            foreach (var effect in effects)
                if (!effect.Bypassed && (effect.Kind is EffectKind.Normalizer or EffectKind.Plugin or EffectKind.RNNoise || effect.Package is not null))
                    return true;
            return false;
        }

        bool CanReuseBake(AudioTrack track, AudioClip? clip, long frames) =>
            current?.PluginCache is { } cache && (currentBakes ??= cache.HasCurrentBakes) &&
            cache.CanReuse(track, clip, project.SampleRate, frames, resolve);

        // Spend one shared frame budget across all uncached passes. Division
        // before multiplication keeps even extreme project durations safe.
        bool ExceedsBudget(AudioTrack track, AudioClip? clip, long frames, bool bake)
        {
            if (frames == 0) return false;
            var chain = EffectPackages.Active(clip?.Effects ?? track.Effects).ToArray();
            if (bake)
            {
                // Even a short uncached voice clip can require native model initialization.
                if (chain.Any(e => e.Kind == EffectKind.RNNoise)) return true;
                // Materialize the input, transform once per active effect, and
                // scan once more for each normalizer in the baked chain.
                return Charge(1L + chain.Length + chain.Count(e => e.Kind == EffectKind.Normalizer));
            }
            var scans = 0;
            for (var slot = 0; slot < chain.Length; slot++)
            {
                if (chain[slot].Kind == EffectKind.Normalizer && !Reusable(slot)) scans++;
            }
            return scans > 0 && Charge(scans);

            bool Charge(long passes)
            {
                if (frames > limit / passes) return true;
                limit -= frames * passes;
                return clip is not null ? resolve(clip.AssetId).IsDiskBacked
                    : track.Clips.Any(c => !c.Muted && resolve(c.AssetId).IsDiskBacked);
            }

            bool Reusable(int slot)
            {
                var key = (clip?.Id ?? track.Id, clip is null, slot);
                if (current is null || !current.Analyses.TryGetValue(key, out var old) ||
                    old.Mono != (track.Layout == TrackChannelLayout.Mono) ||
                    !old.Prefix.AsSpan().SequenceEqual(chain.AsSpan(0, slot))) return false;
                if (clip is not null) return Matches(old.Clips[0], clip, old.Mono);
                if (old.Volume != track.Volume || old.Duration != frames) return false;
                var index = 0;
                foreach (var input in track.Clips)
                {
                    if (input.Muted) continue;
                    if (index >= old.Clips.Length) return false;
                    var previous = old.Clips[index++];
                    if (!Matches(previous, input, old.Mono) || input.Start != previous.Clip.Start ||
                        input.Pan != previous.Clip.Pan ||
                        !EffectPackages.Active(input.Effects).SequenceEqual(previous.Descriptions)) return false;
                }
                return index == old.Clips.Length;
            }
        }

        bool Matches(PreparedClip previous, AudioClip input, bool mono) =>
            previous.FoldInput == mono && previous.Clip.Volume == input.Volume &&
            previous.Clip.Length == input.Length && previous.Clip.SourceOffset == input.SourceOffset &&
            ReferenceEquals(previous.Source, resolve(input.AssetId).Source);
    }
}
