using System.Collections.Immutable;
using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>Pure edit operations; invalid edits cannot partially mutate a project.</summary>
public static class ProjectEdits
{
    /// <summary>Muted and locked clips still own their inputs. History and clipboard
    /// retain their own references; this edit never removes files from disk.</summary>
    public static AudioProject RemoveUnusedMedia(AudioProject project)
    {
        if (project.Assets.IsEmpty) return project;
        var used = project.Tracks.SelectMany(track => track.Clips).Select(clip => clip.AssetId).ToHashSet();
        var assets = project.Assets.RemoveAll(asset => !used.Contains(asset.Id));
        return assets == project.Assets ? project : project with { Assets = assets };
    }

    /// <summary>Add a stereo track by default.</summary>
    public static AudioProject AddTrack(AudioProject project) => AddTrack(project, TrackChannelLayout.Stereo);
    /// <summary>Append a track with the requested layout and a sequential display name.</summary>
    public static AudioProject AddTrack(AudioProject project, TrackChannelLayout layout) =>
        project with { Tracks = project.Tracks.Add(new AudioTrack { Name = $"Track {project.Tracks.Length + 1}", Layout = layout }) };

    /// <summary>Remove a track, rejecting an unknown ID rather than silently doing nothing.</summary>
    public static AudioProject DeleteTrack(AudioProject project, Guid id)
    {
        var tracks = project.Tracks.RemoveAll(t => t.Id == id);
        if (tracks.Length == project.Tracks.Length) throw new ArgumentException("Track not found.", nameof(id));
        return RemoveUnusedMedia(project with { Tracks = tracks });
    }

    /// <summary>Apply a transformation to one track, preserving the original project on a no-op.</summary>
    public static AudioProject UpdateTrack(AudioProject project, Guid id, Func<AudioTrack, AudioTrack> edit)
    {
        var index = project.Tracks.FindIndex(t => t.Id == id);
        if (index < 0) throw new ArgumentException("Track not found.", nameof(id));
        var next = edit(project.Tracks[index]);
        // Returning the original graph for a no-op avoids a spurious history/dirty-state change.
        return next == project.Tracks[index] ? project : project with { Tracks = project.Tracks.SetItem(index, next) };
    }

    /// <summary>Replace a clip within its containing track using an immutable project update.</summary>
    public static AudioProject UpdateClip(AudioProject project, Guid id, Func<AudioClip, AudioClip> edit)
    {
        var track = FindTrack(project, id);
        var index = track.Clips.FindIndex(c => c.Id == id);
        var next = edit(track.Clips[index]);
        // Delegate the track replacement so unchanged clips preserve the original snapshot.
        return next == track.Clips[index] ? project : UpdateTrack(project, track.Id, t => t with { Clips = t.Clips.SetItem(index, next) });
    }

    /// <summary>Locate the track containing a clip or report an unknown clip ID.</summary>
    public static AudioTrack FindTrack(AudioProject project, Guid clipId) =>
        project.Tracks.FirstOrDefault(t => t.Clips.Any(c => c.Id == clipId))
        ?? throw new ArgumentException("Clip not found.", nameof(clipId));

    /// <summary>Register an imported asset and place a clip covering all its frames on a track.</summary>
    public static AudioProject Import(AudioProject project, AudioAsset asset, string name, Guid trackId, long at)
    {
        // Build the new asset list before inserting the referencing clip.
        var next = project with { Assets = project.Assets.Add(asset) };
        return UpdateTrack(next, trackId, t => t with
        {
            Clips = t.Clips.Add(new AudioClip
            {
                AssetId = asset.Id,
                Name = name,
                Start = at,
                Length = asset.FrameCount
            })
        });
    }

    /// <summary>Split a clip at an interior frame without duplicating its underlying asset.</summary>
    public static AudioProject Split(AudioProject project, Guid clipId, long at)
    {
        var track = FindTrack(project, clipId);
        var clip = track.Clips.First(c => c.Id == clipId);
        if (at <= clip.Start || at >= clip.End)
            return project;

        // Both halves share the asset. The right half advances its source window, not the media.
        var leftLength = at - clip.Start;
        var left = clip with { Length = leftLength };
        var right = clip with
        {
            Id = Guid.NewGuid(),
            Start = at,
            SourceOffset = clip.SourceOffset + leftLength,
            Length = clip.Length - leftLength
        };

        // Replace the original in place with its left and right pieces.
        return UpdateTrack(project, track.Id, t => t with
        {
            Clips = t.Clips.SelectMany(c => c.Id == clipId ? new[] { left, right } : [c]).ToImmutableArray()
        });
    }

    /// <summary>Remove a single clip from its containing track.</summary>
    public static AudioProject Delete(AudioProject project, Guid clipId) =>
        RemoveUnusedMedia(DetachClip(project, clipId));

    // Moving also detaches a clip, but its source must survive until reinsertion.
    private static AudioProject DetachClip(AudioProject project, Guid clipId) =>
        UpdateTrack(project, FindTrack(project, clipId).Id,
            t => t with { Clips = t.Clips.RemoveAll(c => c.Id == clipId) });

    /// <summary>Apply the source-aware left-edge trim to a clip.</summary>
    public static AudioProject TrimStart(AudioProject project, Guid clipId, long at) =>
        UpdateClip(project, clipId, c => ClipTrimming.Start(c, at));

    /// <summary>Apply the asset-bounded right-edge trim to a clip.</summary>
    public static AudioProject TrimEnd(AudioProject project, Guid clipId, long at) =>
        UpdateClip(project, clipId, c => ClipTrimming.End(c, project.Assets.First(a => a.Id == c.AssetId), at));

    /// <summary>Insert a clip and register its asset only if that asset is not already present.</summary>
    public static AudioProject InsertClip(AudioProject project, AudioAsset asset, AudioClip clip, Guid track)
    {
        // An existing ID must describe the same asset; otherwise the clip would point at wrong media.
        var existing = project.Assets.FirstOrDefault(a => a.Id == asset.Id);
        if (existing is not null && existing != asset)
            throw new ArgumentException("Asset identity collision.", nameof(asset));

        var next = existing is null ? project with { Assets = project.Assets.Add(asset) } : project;
        return UpdateTrack(next, track, t => t with { Clips = t.Clips.Add(clip) });
    }

    /// <summary>Move an unlocked clip to a track and a nonnegative timeline position.</summary>
    public static AudioProject Move(AudioProject project, Guid clipId, Guid destinationTrack, long start)
    {
        if (start < 0) throw new ArgumentOutOfRangeException(nameof(start));
        var clip = FindTrack(project, clipId).Clips.First(c => c.Id == clipId);
        if (clip.Locked) return project;
        // Remove it from its old track before appending it to the destination.
        return UpdateTrack(DetachClip(project, clipId), destinationTrack,
            t => t with { Clips = t.Clips.Add(clip with { Start = start }) });
    }

    /// <summary>Remove all selected clip IDs across tracks in a new project snapshot.</summary>
    public static AudioProject DeleteClips(AudioProject project, IReadOnlySet<Guid> ids) =>
        RemoveUnusedMedia(project with { Tracks = WithoutClips(project, ids).ToImmutableArray() });

    private static IEnumerable<AudioTrack> WithoutClips(AudioProject project, IReadOnlySet<Guid> ids) =>
        project.Tracks.Select(t => t with { Clips = t.Clips.RemoveAll(c => ids.Contains(c.Id)) });

    /// <summary>Move a selected group together, preserving its timeline and track spacing.</summary>
    public static AudioProject MoveClips(AudioProject project, IReadOnlySet<Guid> ids, long frameDelta, int trackDelta)
    {
        var selected = project.Tracks.SelectMany((t, i) => t.Clips.Where(c => ids.Contains(c.Id)).Select(c => (Clip: c, Track: i))).ToArray();

        // A locked member anchors the whole group; never silently change spacing.
        if (selected.Length == 0 || selected.Any(c => c.Clip.Locked)) return project;

        // Clamp one shared delta for the whole group so relative time/track spacing cannot drift.
        frameDelta = Math.Clamp(frameDelta, -selected.Min(c => c.Clip.Start), long.MaxValue - selected.Max(c => c.Clip.End));
        trackDelta = Math.Clamp(trackDelta, -selected.Min(c => c.Track), project.Tracks.Length - 1 - selected.Max(c => c.Track));

        if (frameDelta == 0 && trackDelta == 0) return project;

        // Remove the group first, then reinsert it into the new immutable track records.
        var tracks = WithoutClips(project, ids).ToArray();

        foreach (var item in selected)
        {
            var i = item.Track + trackDelta;
            tracks[i] = tracks[i] with { Clips = tracks[i].Clips.Add(item.Clip with { Start = item.Clip.Start + frameDelta }) };
        }

        return project with { Tracks = tracks.ToImmutableArray() };
    }

    /// <summary>Set an unlocked clip's start directly, returning the original project if unchanged.</summary>
    public static AudioProject SetClipStart(AudioProject project, Guid id, long start) =>
        UpdateClip(project, id, clip => clip.Locked || clip.Start == start ? clip : clip with { Start = start });

    /// <summary>Find an immutable-array item index or return -1 when absent.</summary>
    private static int FindIndex<T>(this ImmutableArray<T> items, Func<T, bool> predicate)
    {
        for (var i = 0; i < items.Length; i++)
            if (predicate(items[i])) return i;
        return -1;
    }
}
