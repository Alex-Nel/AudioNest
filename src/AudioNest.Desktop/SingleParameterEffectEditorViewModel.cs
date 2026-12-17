using AudioNest.Domain;

namespace AudioNest.Desktop;

/// <summary>Reusable one-parameter gesture handling, separate from the section contract.</summary>
public abstract class SingleParameterEffectEditorViewModel : ClipEffectEditorViewModel, IEffectNumericParameter
{
    protected SingleParameterEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false) : base(owner, clip, index, spec, isTrack) { }

    protected abstract double Minimum { get; }
    protected abstract double Maximum { get; }
    protected abstract double Step { get; }
    protected virtual bool UsesDecibels => false;
    public double EditValue => UsesDecibels ? 20 * Math.Log10(Value) : Value;
    public virtual double EditMinimum => UsesDecibels ? 20 * Math.Log10(Minimum) : Minimum;
    public double EditMaximum => UsesDecibels ? 20 * Math.Log10(Maximum) : Maximum;
    public object EditRevision => Description;

    // Typed values use display units without slider quantization (e.g. dBFS instead of amplitude).
    public void SetExactValue(double value)
    {
        if (!double.IsFinite(value) || value < EditMinimum || value > EditMaximum) return;
        Set((spec, v) => spec with { Value = v }, (float)(UsesDecibels ? Math.Pow(10, value / 20) : value));
    }

    /// <summary>Snap slider edits to steps while retaining exact typed-entry support.</summary>
    public double Value
    {
        get => Current.Value;
        set
        {
            if (!CanEdit || !double.IsFinite(value)) return;
            value = Math.Clamp(Math.Round(value / Step, MidpointRounding.AwayFromZero) * Step, Minimum, Maximum);
            if (Math.Abs(value - Value) < 0.00001) return;
            Set((spec, v) => spec with { Value = v }, (float)value);
        }
    }

    public abstract string ValueText { get; }
}
