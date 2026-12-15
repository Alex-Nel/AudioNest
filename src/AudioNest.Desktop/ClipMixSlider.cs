using Avalonia;
using Avalonia.Controls;

namespace AudioNest.Desktop;

/// <summary>Clip volume/balance slider with one edit per pointer gesture.</summary>
public sealed class ClipMixSlider : Slider
{
    public static readonly StyledProperty<bool> IsPanProperty = AvaloniaProperty.Register<ClipMixSlider, bool>(nameof(IsPan));
    public bool IsPan { get => GetValue(IsPanProperty); set => SetValue(IsPanProperty, value); }
    protected override Type StyleKeyOverride => typeof(Slider);

    /// <summary>Preview volume or balance during pointer capture and commit on release.</summary>
    public ClipMixSlider() => SliderAdjustment.Wire(this, this,
        context => (context as ClipPropertiesViewModel)?.BeginAdjustment(IsPan),
        context => (context as ClipPropertiesViewModel)?.EndAdjustment());
}
