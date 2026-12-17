using System.ComponentModel;
using AudioNest.Domain;

namespace AudioNest.Desktop;

/// <summary>
/// One parameter of a multi-parameter editor. Delegates map shared EffectSpec fields
/// to controls without reflection; the parent owns scope, previews and undo.
/// </summary>
public sealed class EffectParameterViewModel(ClipEffectEditorViewModel owner, string name, double minimum, double maximum,
    double step, Func<EffectSpec, float> read, Func<EffectSpec, float, EffectSpec> write, Func<double, string> display,
    double displayScale = 1) : IEffectNumericParameter
{
    public string Name => name;
    public string? Hint { get; init; }
    public double Minimum => minimum;
    public double Maximum => maximum;
    public double Step => step;
    public double Value
    {
        get => owner.Read(read);
        set
        {
            if (!double.IsFinite(value)) return;
            owner.Set(write, (float)Math.Clamp(Math.Round(value / step, MidpointRounding.AwayFromZero) * step, minimum, maximum));
        }
    }

    public string ValueText => display(Value);
    public double EditValue => Value * displayScale;
    public double EditMinimum => minimum * displayScale;
    public double EditMaximum => maximum * displayScale;
    public bool CanEdit => owner.CanEdit;
    public object EditRevision => owner.Description;

    /// <summary>Apply a typed value in display units without slider step rounding.</summary>
    public void SetExactValue(double value)
    {
        if (!double.IsFinite(value) || value < EditMinimum || value > EditMaximum) return;
        owner.Set(write, (float)(value / displayScale));
    }

    /// <summary>Begin a parent-owned preview of this effect parameter.</summary>
    public void BeginAdjustment() => owner.BeginAdjustment();

    /// <summary>Finish the preview as one effect edit.</summary>
    public void EndAdjustment() => owner.EndAdjustment();
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    /// <summary>Create the shared release-time parameter row.</summary>
    public static EffectParameterViewModel Release(ClipEffectEditorViewModel owner, string? hint = null) =>
        new(owner, "Release", 1, 2000, 1, s => s.ReleaseMs, (s, v) => s with { ReleaseMs = v }, v => $"{v:0.###} ms") { Hint = hint };

    /// <summary>Create a wet-mix row whose exact entry uses percentages.</summary>
    public static EffectParameterViewModel Mix(ClipEffectEditorViewModel owner) =>
        new(owner, "Wet mix", 0, 1, 0.01, s => s.Mix, (s, v) => s with { Mix = v }, v => $"{v * 100:0.###}%", 100);
}
