using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>Build a detached, source-sharing project for one clip's processed audio.</summary>
public static class ClipExport
{
    public static AudioProject Create(AudioProject project, Guid clipId)
    {
        var track = project.Tracks.FirstOrDefault(t => t.Clips.Any(c => c.Id == clipId))
            ?? throw new InvalidOperationException("The clip is no longer in the project.");
        var clip = track.Clips.First(c => c.Id == clipId);

        // Audition switches must not silence an explicit export. All processing and
        // mix settings remain intact; other clips cannot feed the track's effects.
        return project with
        {
            Assets = [project.Assets.First(a => a.Id == clip.AssetId)],
            Tracks = [track with { Muted = false, Solo = false, Clips = [clip with { Start = 0, Muted = false }] }]
        };
    }
}
