using Avalonia.Media;

namespace AudioNest.Desktop;

/// <summary>Shared cached brushes for the timeline's light and dark themes.</summary>
internal sealed record TimelinePalette(IBrush Surface, IBrush Alternate, IBrush Grid, IBrush Text,
    IBrush Muted, IBrush Clip, IBrush ClipSelected, IBrush ClipHeader, IBrush ClipHeaderSelected, IBrush Wave, IBrush Accent)
{
    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));

    private static readonly TimelinePalette Light = new(
        Brush("#E6E7E9"), Brush("#E1E2E4"), Brush("#CED0D3"), Brush("#202124"), Brush("#666A70"),
        Brush("#E2E8ED"), Brush("#D1E3F3"), Brush("#D4DDE5"), Brush("#BDD4E8"), Brush("#466883"), Brush("#2864A0"));

    private static readonly TimelinePalette Dark = new(
        Brush("#202124"), Brush("#252629"), Brush("#45474B"), Brush("#F0F0F0"), Brush("#B4B7BE"),
        Brush("#3C454E"), Brush("#3C566F"), Brush("#303840"), Brush("#30465B"), Brush("#B3CDE3"), Brush("#8CBDFA"));
        
    /// <summary>Choose cached brushes without allocating a new palette per redraw.</summary>
    public static TimelinePalette For(MainViewModel vm) => vm.IsDarkMode ? Dark : Light;
}
