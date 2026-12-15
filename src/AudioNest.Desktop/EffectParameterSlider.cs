using Avalonia.Controls;

namespace AudioNest.Desktop;

/// <summary>Preview on the live graph, commit one metadata edit per pointer gesture.</summary>
public sealed class EffectParameterSlider : Slider
{
    protected override Type StyleKeyOverride => typeof(Slider);

    /// <summary>Capture a parameter drag and commit after the slider's final value event.</summary>
    public EffectParameterSlider() => SliderAdjustment.Wire(this, this,
        context =>
        {
            if (context is ClipEffectEditorViewModel editor) editor.BeginAdjustment();
            else if (context is EffectParameterViewModel parameter) parameter.BeginAdjustment();
        },
        context =>
        {
            if (context is ClipEffectEditorViewModel editor) editor.EndAdjustment();
            else if (context is EffectParameterViewModel parameter) parameter.EndAdjustment();
        });
}
