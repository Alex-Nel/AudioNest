using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>A resolved clip start and the timeline guide it snapped to, if any.</summary>
public readonly record struct ClipSnap(long Start, long? Target);
/// <summary>A resolved trim edge and the timeline guide it snapped to, if any.</summary>
public readonly record struct ClipTrimSnap(long Frame, long? Target);

/// <summary>Frame-based magnetic snapping, independent of UI coordinates and zoom.</summary>
public static class ClipSnapping
{
    /// <summary>Find the nearest clip edge to a nonnegative playhead position within tolerance.</summary>
    public static long SnapPlayhead(AudioProject project, long proposed, long tolerance)
    {
        var position = Math.Max(0, proposed);
        var best = position;
        var distance = long.MaxValue;

        // Only strictly closer edges replace the current choice; a tie keeps the first edge found.
        foreach (var clip in project.Tracks.SelectMany(t => t.Clips))
        {
            foreach (var edge in new[] { clip.Start, clip.End })
            {
                var delta = Math.Abs(edge - position);
                if (delta <= tolerance && delta < distance)
                {
                    best = edge;
                    distance = delta;
                }
            }
        }

        return best;
    }

    /// <summary>Snap only the resized edge, ignoring itself but not other selected
    /// clips. Unreachable source/one-frame bounds are never magnetic targets.</summary>
    public static ClipTrimSnap ResolveTrim(AudioProject project, AudioClip clip, long proposed, bool start, long playhead, long tolerance)
    {
        if (clip.Locked)
            return new(start ? clip.Start : clip.End, null);

        var asset = project.Assets.First(a => a.Id == clip.AssetId);

        // A left trim cannot reveal frames before zero or the source start. A right trim
        // cannot pass the asset end; either trim must leave at least one frame.
        var minimum = start ? Math.Max(0, clip.Start - clip.SourceOffset) : clip.Start + 1;
        var maximum = start ? clip.End - 1 : clip.Start + Math.Min(asset.FrameCount - clip.SourceOffset, long.MaxValue - clip.Start);

        var frame = Math.Clamp(proposed, minimum, maximum);
        var best = frame;
        long? guide = null;
        var distance = long.MaxValue;
        
        void Consider(long target)
        {
            // Invalid or farther targets cannot change the edge or its displayed guide.
            if (target < minimum || target > maximum) return;
            var delta = Math.Abs(target - frame);
            if (delta > tolerance || delta >= distance) return;
            best = target;
            guide = target;
            distance = delta;
        }

        // Test the playhead first so it wins equal-distance ties against clip edges.
        Consider(playhead);
        foreach (var other in project.Tracks.SelectMany(t => t.Clips))
        {
            if (other.Id == clip.Id) continue;
            Consider(other.Start);
            Consider(other.End);
        }

        return new(best, guide);
    }

    /// <summary>Snap either edge of a moving clip to the playhead or another clip's edge.</summary>
    public static ClipSnap Resolve(AudioProject project, AudioClip moving, long proposedStart, long playhead, long tolerance, IReadOnlySet<Guid>? ignore = null)
    {
        // Clamp before searching so both edges remain representable on the timeline.
        var start = Math.Clamp(proposedStart, 0, long.MaxValue - moving.Length);
        var bestStart = start;
        long? guide = null;
        var bestDistance = long.MaxValue;

        void Consider(long target)
        {
            // Align either moving edge to the target; ties keep the first candidate (playhead first).
            foreach (var candidate in new[] { target, target - moving.Length })
            {
                if (candidate < 0 || candidate > long.MaxValue - moving.Length) continue;
                var distance = Math.Abs(candidate - start);
                if (distance > tolerance || distance >= bestDistance) continue;
                bestDistance = distance;
                bestStart = candidate;
                guide = target;
            }
        }

        // Ignore the moving clip and optionally its companions during grouped moves,
        // since their own edges must not attract the group.
        Consider(playhead);
        foreach (var clip in project.Tracks.SelectMany(t => t.Clips))
        {
            if (clip.Id == moving.Id || ignore?.Contains(clip.Id) == true) continue;
            Consider(clip.Start);
            Consider(clip.End);
        }
        
        return new ClipSnap(bestStart, guide);
    }
}
