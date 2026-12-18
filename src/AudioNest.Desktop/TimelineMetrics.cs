namespace AudioNest.Desktop;

/// <summary>Shared layout metrics; timeline drawing and real track controls use the same row size.</summary>
public static class TimelineMetrics
{
    public const double HeaderWidth = 228;
    public const double MinimumHeaderWidth = 200;
    public const double MaximumHeaderWidth = 1000;
    public const double MinimumViewportWidth = 240;
    public const double MaximumInspectorWidth = 1200;
    public const double RulerHeight = 32;
    public const double TrackHeight = 164;
    public const double MaximumTrackHeight = 600;
    public const double SnapPixels = 8;
    public const double DetailZoom = 800;
    public const double MaximumZoom = 48000;
}
