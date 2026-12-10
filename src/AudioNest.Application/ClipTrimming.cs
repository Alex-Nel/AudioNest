using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>Non-destructive edge edits; source frames are revealed, never stretched or repeated.</summary>
public static class ClipTrimming
{
    /// <summary>Move the left edge while keeping the clip's right edge and source alignment fixed.</summary>
    public static AudioClip Start(AudioClip clip, long at)
    {
        // Locked clips are not editable; return the same snapshot.
        if (clip.Locked) return clip;

        // The earliest edge can only reveal source frames before the current offset.
        // The latest edge leaves at least one frame visible.
        var start = Math.Clamp(at, Math.Max(0, clip.Start - clip.SourceOffset), clip.End - 1);

        // Moving the left edge advances timeline and source together, preserving the right edge.
        return start == clip.Start ? clip : clip with
        {
            Start = start,
            SourceOffset = clip.SourceOffset + (start - clip.Start),
            Length = clip.End - start
        };
    }

    /// <summary>Move the right edge within the available source audio, without changing the left edge.</summary>
    public static AudioClip End(AudioClip clip, AudioAsset asset, long at)
    {
        if (clip.Locked) return clip;

        // Available source frames cap the right edge; limit the addition to avoid long overflow.
        var maximum = clip.Start + Math.Min(asset.FrameCount - clip.SourceOffset, long.MaxValue - clip.Start);

        // Keep at least one frame and do not reveal audio beyond the asset's end.
        var end = Math.Clamp(at, clip.Start + 1, maximum);
        
        return end == clip.End ? clip : clip with { Length = end - clip.Start };
    }
}
