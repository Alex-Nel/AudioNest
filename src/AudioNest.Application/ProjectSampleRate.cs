using System.Collections.Immutable;
using AudioNest.Domain;

namespace AudioNest.Application;

/// <summary>Pure clock conversion. Audio is decoded separately from original
/// media; frame boundaries are quantized to the nearest new sample frame.</summary>
public static class ProjectSampleRate
{
    /// <summary>Reject sample rates outside the supported project range.</summary>
    public static void Validate(int rate)
    {
        if (rate is < 8000 or > 192000)
            throw new ArgumentOutOfRangeException(nameof(rate), "Sample rate must be between 8,000 and 192,000 Hz.");
    }

    /// <summary>Convert a nonnegative frame count, rounding to the nearest destination frame.</summary>
    // Wide intermediate arithmetic rounds once without overflowing long project-frame values.
    private static Int128 Scaled(long frame, int from, int to)
    {
        Validate(from);
        Validate(to);
        if (frame < 0) throw new ArgumentOutOfRangeException(nameof(frame));
        return ((Int128)frame * to + from / 2) / from;
    }

    /// <summary>Convert a frame position, throwing if the result exceeds a long.</summary>
    public static long Frame(long frame, int from, int to) => checked((long)Scaled(frame, from, to));
    /// <summary>Convert a cursor position, saturating at the largest representable frame.</summary>
    public static long Cursor(long frame, int from, int to) => (long)Int128.Min(long.MaxValue, Scaled(frame, from, to));

    /// <summary>Reclock a project using separately decoded media lengths at the new rate.</summary>
    public static AudioProject Change(AudioProject project, int rate, IReadOnlyDictionary<Guid, long> decodedFrames)
    {
        Validate(rate);

        if (rate == project.SampleRate)
            return project;

        long Scale(long frame) => Frame(frame, project.SampleRate, rate);
        
        // Require a decoded length for every asset and reject large deviations from the
        // expected resampled duration before changing any clips.
        var assets = project.Assets.Select(a =>
        {
            if (!decodedFrames.TryGetValue(a.Id, out var frames) || frames <= 0)
                throw new InvalidDataException("Missing converted audio.");
            // Different decoders can round resampled asset lengths differently.
            var tolerance = (long)Math.Ceiling(rate / (double)project.SampleRate) + 2;
            if (Math.Abs(frames - Scale(a.FrameCount)) > tolerance)
                throw new InvalidDataException("Project media length has changed.");
            return a with { FrameCount = frames };
        }).ToImmutableArray();

        var lengths = assets.ToDictionary(a => a.Id, a => a.FrameCount);
        
        AudioClip Convert(AudioClip clip)
        {
            // Scale endpoints, not length alone, so adjacent boundaries round consistently.
            var start = Scale(clip.Start);
            var end = Scale(clip.End);
            // Keep the source window inside the decoded asset, even if quantization
            // collapses an old boundary or lands at the very end of the media.
            var offset = Math.Min(Scale(clip.SourceOffset), lengths[clip.AssetId] - 1);
            var length = Math.Min(Math.Max(1, end - start), lengths[clip.AssetId] - offset);
            if (length > long.MaxValue - start)
                throw new OverflowException("Converted clip exceeds the timeline limit.");

            return clip with { Start = start, SourceOffset = offset, Length = length };
        }

        // Publish all converted assets and clips together, then verify project invariants.
        var next = project with
        {
            SampleRate = rate,
            Assets = assets,
            Tracks = project.Tracks.Select(t => t with { Clips = t.Clips.Select(Convert).ToImmutableArray() }).ToImmutableArray()
        };

        next.Validate();
        
        return next;
    }
}
