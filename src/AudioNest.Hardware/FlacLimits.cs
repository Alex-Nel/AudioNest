namespace AudioNest.Hardware;

public static class FlacLimits
{
    // STREAMINFO stores the number of samples per channel in 36 bits.
    // Zero means unknown on input; finished exports always carry an exact count.
    public const long MaxFrames = (1L << 36) - 1;

    public static void RequireFrameCount(long frames)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frames);
        if (frames > MaxFrames)
            throw new NotSupportedException("This mix exceeds FLAC's 36-bit frame count. Export as WAV or split the mix.");
    }
}
