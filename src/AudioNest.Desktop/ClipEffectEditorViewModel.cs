using System.ComponentModel;
using AudioNest.Domain;

namespace AudioNest.Desktop;

/// <summary>Common section lifecycle only. Future multi-parameter effects derive
/// directly from this class and supply their own view and parameter properties.</summary>
public abstract class ClipEffectEditorViewModel : INotifyPropertyChanged
{
    protected readonly MainViewModel Owner;
    protected EffectSpec Spec;
    private EffectSpec? _preview;
    private readonly HashSet<EffectSpec> _versions = new(ReferenceEqualityComparer.Instance);
    private bool _isExpanded = true;
    private bool _isReordering;
    protected EffectSpec Current => _preview ?? Spec;
    protected ClipEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false)
    {
        Owner = owner;
        ClipId = clip;
        Target = new(clip, isTrack);
        Index = index;
        Spec = spec;
        _versions.Add(spec);
        Remove = new(() => Commit(null), () => CanEdit);
    }
    public Guid ClipId { get; }
    public EffectTarget Target { get; }
    public int Index { get; internal set; }
    internal EffectSpec Description => Spec;
    internal bool Matches(EffectSpec spec) => _versions.Contains(spec) ||
        Spec.Package is { } package && spec.Package?.InstanceId == package.InstanceId;
    public Guid? ParentPackageId { get; internal set; }
    public bool IsPackageChild => ParentPackageId is not null;
    public bool IsPackage => Kind == EffectKind.Package;
    public string HeaderSummary => this is PackageEffectEditorViewModel package ? package.Summary : "";
    public string HeaderDescription => this is PackageEffectEditorViewModel package ? package.DescriptionText : "";
    public bool HasHeaderDescription => !string.IsNullOrWhiteSpace(HeaderDescription);
    public string EnabledHint => $"{(Enabled ? "Bypass" : "Enable")} {Name}";
    public EffectKind Kind => Spec.Kind;
    public abstract string Name { get; }
    public bool CanEdit => Owner.HasEffectTarget && Owner.FocusedTarget == Target && Owner.Inspector.Contains(this);
    public IReadOnlyList<EffectParameterViewModel> Parameters { get; protected set; } = [];
    public bool Enabled
    {
        get => !Spec.Bypassed;
        set { if (CanEdit && value != Enabled) Commit(Spec with { Bypassed = !value }); }
    }
    public UiCommand Remove { get; }
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            Changed();
        }
    }
    public string ExpansionGlyph => IsExpanded ? "▾" : "▸";
    public string ExpansionHint => $"{(IsExpanded ? "Collapse" : "Expand")} {Name}";
    public string RemoveHint => $"Remove {Name}";
    public bool IsReordering
    {
        get => _isReordering;
        internal set { if (_isReordering != value) { _isReordering = value; Changed(); } }
    }
    public void MoveTo(int index)
    {
        if (CanEdit) Owner.ReorderEffect(Target, Index, Spec, index, ParentPackageId);
    }
    public void MoveToContainer(Guid? packageId, int insertion)
    {
        if (CanEdit) Owner.MoveEffect(Target, ParentPackageId, Index, Spec, packageId, insertion);
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        foreach (var parameter in Parameters) parameter.Refresh();
    }
    protected void Commit(EffectSpec? replacement)
    {
        if (CanEdit) Owner.ChangeEffect(Target, Index, Spec, replacement, ParentPackageId);
    }
    internal double Read(Func<EffectSpec, float> read) => read(Current);
    internal void Set(Func<EffectSpec, float, EffectSpec> change, float value)
    {
        if (!CanEdit) return;
        var next = change(Current, value);
        if (next == Current) return;
        if (_preview is not null)
        {
            _preview = next;
            Owner.PreviewEffect(Target, Index, Spec, next, ParentPackageId);
            Changed();
        }
        else Commit(next);
    }
    public void BeginAdjustment() { if (CanEdit) _preview = Spec; }
    public virtual void CancelAdjustment()
    {
        if (_preview is null) return;
        _preview = null;
        Owner.RestoreMixPreview();
        Changed();
    }
    public void EndAdjustment()
    {
        var next = _preview;
        _preview = null;
        if (next is not null)
        {
            if (CanEdit) Commit(next);
            else Owner.RestoreMixPreview();
        }
        Changed();
    }
    public virtual void Refresh(EffectSpec spec) { _versions.Add(spec); Spec = spec; Changed(); Remove.Refresh(); }
}

/// <summary>Reusable one-parameter gesture handling, separate from the section contract.</summary>
public abstract class SingleParameterEffectEditorViewModel : ClipEffectEditorViewModel, IEffectNumericParameter
{
    protected SingleParameterEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, clip, index, spec, isTrack) { }
    protected abstract double Minimum { get; }
    protected abstract double Maximum { get; }
    protected abstract double Step { get; }
    protected virtual bool UsesDecibels => false;
    public double EditValue => UsesDecibels ? 20 * Math.Log10(Value) : Value;
    public double EditMinimum => UsesDecibels ? 20 * Math.Log10(Minimum) : Minimum;
    public double EditMaximum => UsesDecibels ? 20 * Math.Log10(Maximum) : Maximum;
    public object EditRevision => Description;
    public void SetExactValue(double value)
    {
        if (!double.IsFinite(value) || value < EditMinimum || value > EditMaximum) return;
        Set((spec, v) => spec with { Value = v }, (float)(UsesDecibels ? Math.Pow(10, value / 20) : value));
    }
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

public sealed class GainEffectEditorViewModel : SingleParameterEffectEditorViewModel
{
    public GainEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, clip, index, spec, isTrack) { }
    public override string Name => "Gain";
    protected override double Minimum => 0;
    protected override double Maximum => 16;
    protected override double Step => 0.05;
    public override string ValueText => $"{Value:0.00####}×";
}

public sealed class LimiterEffectEditorViewModel : SingleParameterEffectEditorViewModel
{
    public LimiterEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, clip, index, spec, isTrack)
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

/// <summary>Explicit, AOT-safe editor registration; pair new entries with typed XAML templates.</summary>
public static class ClipEffectEditorFactory
{
    public static ClipEffectEditorViewModel Create(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false) => spec.Kind switch
    {
        EffectKind.Gain => new GainEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.HardLimiter or EffectKind.Limiter => new LimiterEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Compressor => new CompressorEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Normalizer => new NormalizerEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.NoiseReduction => new NoiseReductionEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Amplifier => new AmplifierEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Reverb => new ReverbEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Echo => new EchoEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Distortion => new DistortionEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Plugin => new PluginEffectEditorViewModel(owner, clip, index, spec, isTrack),
        EffectKind.Package => new PackageEffectEditorViewModel(owner, clip, index, spec, isTrack),
        _ => throw new NotSupportedException($"No clip editor registered for {spec.Kind}.")
    };
}

public sealed class PluginEffectEditorViewModel : ClipEffectEditorViewModel
{
    public PluginEffectEditorViewModel(MainViewModel owner, Guid clip, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, clip, index, spec, isTrack)
    {
        OpenInterface = new(() => Owner.RequestPluginEditor(this), () => CanOpen);
    }
    public override string Name => Spec.Plugin!.Name;
    public PluginSpec Plugin => Spec.Plugin!;
    public bool CanOpen => CanEdit && Owner.Plugins.Find(Plugin)?.Available == true;
    public string PluginStatus => Owner.Plugins.Find(Plugin)?.Available == true
        ? $"{Plugin.Technology} · Settings take effect when you Apply."
        : $"{Owner.Plugins.Status(Plugin)}. Audio passes through; saved settings are retained.";
    public UiCommand OpenInterface { get; }
    public override void Refresh(EffectSpec spec) { base.Refresh(spec); OpenInterface.Refresh(); }
    public void ApplyState(EffectSpec expected, string state)
    {
        if (CanEdit && ReferenceEquals(Spec, expected) && state != Plugin.State)
            Commit(Spec with { Plugin = Plugin with { State = state } });
    }
}

public sealed class EffectParameterViewModel(ClipEffectEditorViewModel owner, string name, double minimum, double maximum,
    double step, Func<EffectSpec, float> read, Func<EffectSpec, float, EffectSpec> write, Func<double, string> display,
    double displayScale = 1) : IEffectNumericParameter
{
    public string Name => name;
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
    public void SetExactValue(double value)
    {
        if (!double.IsFinite(value) || value < EditMinimum || value > EditMaximum) return;
        owner.Set(write, (float)(value / displayScale));
    }
    public void BeginAdjustment() => owner.BeginAdjustment();
    public void EndAdjustment() => owner.EndAdjustment();
    public event PropertyChangedEventHandler? PropertyChanged;
    public void Refresh() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    public static EffectParameterViewModel Release(ClipEffectEditorViewModel owner) =>
        new(owner, "Release", 1, 2000, 1, s => s.ReleaseMs, (s, v) => s with { ReleaseMs = v }, v => $"{v:0.###} ms");
    public static EffectParameterViewModel Mix(ClipEffectEditorViewModel owner) =>
        new(owner, "Wet mix", 0, 1, 0.01, s => s.Mix, (s, v) => s with { Mix = v }, v => $"{v * 100:0.###}%", 100);
}

public sealed class CompressorEffectEditorViewModel : ClipEffectEditorViewModel
{
    public CompressorEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, id, index, spec, isTrack)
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
    public NormalizerEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, id, index, spec, isTrack) { }
    public override string Name => "Normalizer";
    protected override double Minimum => 0.01;
    protected override double Maximum => 1;
    protected override double Step => 0.01;
    protected override bool UsesDecibels => true;
    public override string ValueText => $"{20 * Math.Log10(Value):0.0###} dBFS";
}

public sealed class NoiseReductionEffectEditorViewModel : ClipEffectEditorViewModel
{
    public NoiseReductionEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, id, index, spec, isTrack)
    {
        Parameters =
        [
            new(this, "Noise floor", -90, -10, 0.5, s => s.Value, (s, v) => s with { Value = v }, v => $"{v:0.0###} dBFS"),
            new(this, "Reduction", 0, 36, 0.5, s => s.ReductionDb, (s, v) => s with { ReductionDb = v }, v => $"{v:0.0###} dB"),
            new(this, "Attack", 0.1, 200, 0.1, s => s.AttackMs, (s, v) => s with { AttackMs = v }, v => $"{v:0.0###} ms"),
            EffectParameterViewModel.Release(this)
        ];
    }
    public override string Name => "Noise Reduction";
}

public sealed class AmplifierEffectEditorViewModel : SingleParameterEffectEditorViewModel
{
    public AmplifierEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, id, index, spec, isTrack) { }
    public override string Name => "Amplifier";
    protected override double Minimum => -60;
    protected override double Maximum => 36;
    protected override double Step => 0.5;
    public override string ValueText => $"{Value:+0.0###;-0.0###;0.0} dB";
    public string MultiplierText => $"{Math.Pow(10, Value / 20):0.00}× amplitude";
}

public sealed class ReverbEffectEditorViewModel : ClipEffectEditorViewModel
{
    public ReverbEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, id, index, spec, isTrack)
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
    public EchoEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, id, index, spec, isTrack)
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
    public DistortionEffectEditorViewModel(MainViewModel owner, Guid id, int index, EffectSpec spec, bool isTrack = false)
        : base(owner, id, index, spec, isTrack)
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
