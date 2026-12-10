using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>Immutable session clipboard metadata, independent of selection and subsequent edits.</summary>
public sealed record ClipClipboardItem(AudioClip Clip, AudioAsset Asset, int SampleRate)
{
    /// <summary>Capture a clip together with its media metadata and project clock for later pasting.</summary>
    public static ClipClipboardItem Capture(AudioProject project, Guid clipId)
    {
        // Resolve the containing track first, then retain the clip and its referenced asset.
        var clip = ProjectEdits.FindTrack(project, clipId).Clips.First(c => c.Id == clipId);
        return new(clip, project.Assets.First(a => a.Id == clip.AssetId), project.SampleRate);
    }
}
