using AudioNest.Domain;

namespace AudioNest.Desktop;

// Concrete editors declare ranges, units and field mappings; lifecycle/commit logic stays in the bases.
public sealed class GainEffectEditorViewModel : SingleParameterEffectEditorViewModel
{
    public GainEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, clip, index, spec, isTrack) { }
    public override string Name => "Gain";
    protected override double Minimum => 0;
    protected override double Maximum => 16;
    protected override double Step => 0.05;
    protected override bool UsesDecibels => true;
    public override double EditMinimum => -60;
    public override string ValueText => Value == 0 ? "−∞ dB" : $"{EditValue:+0.0###;-0.0###;0.0} dB";

    // Reserve one slider step below -60 dB for digital silence. Never quantize
    // a loaded multiplier or a typed value just to position the thumb.
    public double SliderMinimum => EditMinimum - 0.1;
    public double SliderDecibels
    {
        get => Value == 0 ? SliderMinimum : Math.Max(EditMinimum, EditValue);
        set
        {
            if (!double.IsFinite(value)) return;
            var db = Math.Round(value, 1, MidpointRounding.AwayFromZero);
            if (db < EditMinimum) Set((spec, v) => spec with { Value = v }, 0);
            else SetExactValue(Math.Min(db, EditMaximum));
        }
    }
}

public sealed class LimiterEffectEditorViewModel : SingleParameterEffectEditorViewModel
{
    /// <summary>Expose release time for the smooth limiter but not the hard clipper.</summary>
    public LimiterEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false) : base(owner, clip, index, spec, isTrack)
    {
        if (spec.Kind == EffectKind.Limiter)
            Parameters = [EffectParameterViewModel.Release(this)];
    }
    public override string Name => BuiltInEffects.Name(Kind);
    protected override double Minimum => 0.01;
    protected override double Maximum => 1;
    protected override double Step => 0.01;
    protected override bool UsesDecibels => true;
    public override string ValueText => $"{20 * Math.Log10(Value):0.0###} dBFS";
}

public sealed class CompressorEffectEditorViewModel : ClipEffectEditorViewModel
{
    /// <summary>Bind threshold, ratio, envelope timing, and makeup gain to effect fields.</summary>
    public CompressorEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false) : base(owner, id, index, spec, isTrack)
    {
        Parameters =
        [
            new(this, "Threshold", -60, 0, 0.5, s => s.Value, (s, v) => s with { Value = v }, v => $"{v:0.0###} dB"),
            new(this, "Ratio", 1, 20, 0.1, s => s.Ratio, (s, v) => s with { Ratio = v }, v => $"{v:0.0###}:1"),
            new(this, "Attack", 0.1, 200, 0.1, s => s.AttackMs, (s, v) => s with { AttackMs = v }, v => $"{v:0.0###} ms"),
            EffectParameterViewModel.Release(this),
            new(this, "Makeup", 0, 24, 0.5, s => s.MakeupDb, (s, v) => s with { MakeupDb = v }, v => $"{v:0.0###} dB")
        ];
    }
    public override string Name => "Compressor";
}

public sealed class NormalizerEffectEditorViewModel : SingleParameterEffectEditorViewModel
{
    public NormalizerEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false) : base(owner, id, index, spec, isTrack) { }
    public override string Name => "Normalizer";
    protected override double Minimum => 0.01;
    protected override double Maximum => 1;
    protected override double Step => 0.01;
    protected override bool UsesDecibels => true;
    public override string ValueText => $"{20 * Math.Log10(Value):0.0###} dBFS";
}

public sealed class NoiseReductionEffectEditorViewModel : ClipEffectEditorViewModel
{
    /// <summary>Expose noise floor, suppression depth, and smoothing controls.</summary>
    public NoiseReductionEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false) : base(owner, id, index, spec, isTrack)
    {
        Parameters =
        [
            new(this, "Noise floor", -90, -10, 0.5, s => s.Value, (s, v) => s with { Value = v }, v => $"{v:0.0###} dBFS")
                { Hint = "Estimated background level. Raise it to suppress louder noise, at the risk of losing quiet sounds." },
            new(this, "Reduction", 0, 36, 0.5, s => s.ReductionDb, (s, v) => s with { ReductionDb = v }, v => $"{v:0.0###} dB")
                { Hint = "Maximum amount to turn down noise in each frequency band. 0 dB leaves it unchanged." },
            new(this, "Attack", 0.1, 200, 0.1, s => s.AttackMs, (s, v) => s with { AttackMs = v }, v => $"{v:0.0###} ms")
                { Hint = "How quickly sound returns to full volume. Shorter times preserve the beginnings of words." },
            EffectParameterViewModel.Release(this, "How quickly suppression returns as sound fades. Longer times smooth the gaps between words.")
        ];
    }
    public override string Name => "Noise Reduction";
    public bool IsMultiband => Kind == EffectKind.NoiseReduction;

    // Both methods share one editor. Keep the manual settings when switching back.
    public int MethodIndex
    {
        get => IsMultiband ? 0 : 1;
        set
        {
            if (value is not (0 or 1) || value == MethodIndex) return;
            Commit(Spec with { Kind = value == 0 ? EffectKind.NoiseReduction : EffectKind.RNNoise });
        }
    }
}

public sealed class AmplifierEffectEditorViewModel : SingleParameterEffectEditorViewModel
{
    public AmplifierEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false) : base(owner, id, index, spec, isTrack) { }
    public override string Name => "Amplifier";
    protected override double Minimum => -60;
    protected override double Maximum => 36;
    protected override double Step => 0.5;
    public override string ValueText => $"{Value:+0.0###;-0.0###;0.0} dB";
    public string MultiplierText => $"{Math.Pow(10, Value / 20):0.00}× amplitude";
}

public sealed class ReverbEffectEditorViewModel : ClipEffectEditorViewModel
{
    /// <summary>Expose decay, damping, and wet mix for the prepared reverb.</summary>
    public ReverbEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false) : base(owner, id, index, spec, isTrack)
    {
        Parameters =
        [
            new(this, "Decay", 0.2, 10, 0.1, s => s.Value, (s, v) => s with { Value = v }, v => $"{v:0.0###} s"),
            new(this, "Damping", 0, 0.95, 0.01, s => s.Damping, (s, v) => s with { Damping = v }, v => $"{v * 100:0.###}%", 100),
            EffectParameterViewModel.Mix(this)
        ];
    }

    public override string Name => "Reverb";
}

public sealed class EchoEffectEditorViewModel : ClipEffectEditorViewModel
{
    /// <summary>Expose delay length, feedback, and dry/wet mix.</summary>
    public EchoEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false) : base(owner, id, index, spec, isTrack)
    {
        Parameters =
        [
            new(this, "Delay", 10, 2000, 1, s => s.Value, (s, v) => s with { Value = v }, v => $"{v:0.###} ms"),
            new(this, "Feedback", 0, 0.9, 0.01, s => s.Feedback, (s, v) => s with { Feedback = v }, v => $"{v * 100:0.###}%", 100),
            EffectParameterViewModel.Mix(this)
        ];
    }

    public override string Name => "Echo";
}

public sealed class DistortionEffectEditorViewModel : ClipEffectEditorViewModel
{
    /// <summary>Expose drive, wet-only trim, and mix without changing dry gain.</summary>
    public DistortionEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false) : base(owner, id, index, spec, isTrack)
    {
        Parameters =
        [
            new(this, "Drive", 0, 36, 0.5, s => s.Value, (s, v) => s with { Value = v }, v => $"{v:0.0###} dB"),
            new(this, "Wet output", -36, 0, 0.5, s => s.OutputDb, (s, v) => s with { OutputDb = v }, v => $"{v:0.0###} dB"),
            EffectParameterViewModel.Mix(this)
        ];
    }

    public override string Name => "Distortion";
}
