using System.Collections.Immutable;
using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>A captured clip and its track position relative to the first selected track.</summary>
public sealed record ClipboardClip(ClipClipboardItem Item, int TrackOffset);
/// <summary>Metadata snapshot preserving relative time, intervening tracks and their layouts.</summary>
public sealed record ClipClipboardGroup(ImmutableArray<ClipboardClip> Clips, ImmutableArray<TrackChannelLayout> Layouts, long Origin, int SampleRate)
{
    /// <summary>Capture selected clips and the full span of tracks needed to preserve their spacing.</summary>
    public static ClipClipboardGroup Capture(AudioProject project, IReadOnlySet<Guid> ids)
    {
        // Find the outermost selected tracks, including any unselected tracks between them.
        var indices = project.Tracks.Select((t, i) => (Track: t, Index: i)).Where(t => t.Track.Clips.Any(c => ids.Contains(c.Id))).Select(t => t.Index).ToArray();

        if (indices.Length == 0)
            throw new ArgumentException("No clips selected.", nameof(ids));

        var first = indices.Min();
        var last = indices.Max();

        // Store each clip's offset from the first track and copy layouts for the entire span.
        // The earliest selected start becomes the time origin used for relative placement.
        var clips = project.Tracks.SelectMany((t, i) => t.Clips.Where(c => ids.Contains(c.Id)).Select(c => new ClipboardClip(ClipClipboardItem.Capture(project, c.Id), i - first))).ToImmutableArray();
        return new(clips, project.Tracks.Skip(first).Take(last - first + 1).Select(t => t.Layout).ToImmutableArray(), clips.Min(c => c.Item.Clip.Start), project.SampleRate);
    }
}
