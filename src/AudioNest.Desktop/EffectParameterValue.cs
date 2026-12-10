using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace AudioNest.Desktop;

/// <summary>Displayed units and exact entry, independent of a slider's tick spacing.</summary>
public interface IEffectNumericParameter : INotifyPropertyChanged
{
    string ValueText { get; }
    double EditValue { get; }
    double EditMinimum { get; }
    double EditMaximum { get; }
    bool CanEdit { get; }
    object EditRevision { get; }
    void SetExactValue(double value);
}

/// <summary>Click a formatted value to type; Enter/focus loss commits once, Escape cancels.</summary>
public sealed class EffectParameterValue : TextBox
{
    private IEffectNumericParameter? _parameter;
    private object? _revision;
    private string? _initialText;
    private bool _editing;
    private bool _committing;
    protected override Type StyleKeyOverride => typeof(TextBox);

    /// <summary>Bind editable numeric text to the current parameter revision.</summary>
    public EffectParameterValue()
    {
        Classes.Add("effectValue");
        ToolTip.SetTip(this, "Type an exact value. Enter applies; Escape cancels.");
        DataContextChanged += (_, _) => Bind();
        AttachedToVisualTree += (_, _) => Bind();
        DetachedFromVisualTree += (_, _) => { Unbind(); _editing = false; };
    }

    private void Unbind()
    {
        if (_parameter is not null) _parameter.PropertyChanged -= OnParameterChanged;
    }

    /// <summary>Abandon an old typed value when the bound parameter changes.</summary>
    private void Bind()
    {
        Unbind();
        _parameter = DataContext as IEffectNumericParameter;
        if (_parameter is not null) _parameter.PropertyChanged += OnParameterChanged;
        Cancel();
    }

    private void OnParameterChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Abandon typed input if its effect revision changed elsewhere; never overwrite a newer edit.
        if (_committing) return;
        if (!_editing || _parameter?.CanEdit != true || !ReferenceEquals(_revision, _parameter.EditRevision)) Cancel();
    }

    /// <summary>Start exact-value entry with all digits selected for replacement.</summary>
    private void Begin()
    {
        if (_editing || _parameter?.CanEdit != true) return;
        _editing = true;
        _revision = _parameter.EditRevision;
        Text = _initialText = _parameter.EditValue.ToString("G7", CultureInfo.CurrentCulture);
        Classes.Remove("invalid");
        SelectAll();
    }

    protected override void OnGotFocus(GotFocusEventArgs e)
    {
        base.OnGotFocus(e);
        Begin();
        Dispatcher.UIThread.Post(() => { if (_editing && IsFocused) SelectAll(); });
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var starting = !_editing;
        Begin();
        base.OnPointerPressed(e);
        if (starting) Dispatcher.UIThread.Post(() => { if (_editing && IsFocused) SelectAll(); });
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        Begin();
        Classes.Remove("invalid");
        base.OnTextInput(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Cancel(); e.Handled = true; return; }
        if (e.Key == Key.Enter) { Commit(); e.Handled = true; return; }
        if (e.Key is Key.Back or Key.Delete) Begin();
        if ((e.Key is Key.V or Key.X) && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0) Begin();
        base.OnKeyDown(e);
    }

    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e)
    {
        Commit();
        Cancel();
        base.OnLostFocus(e);
    }

    /// <summary>Parse local or invariant digits, clamp, and apply a single exact edit.</summary>
    private void Commit()
    {
        if (!_editing || _parameter?.CanEdit != true || !ReferenceEquals(_revision, _parameter.EditRevision)) { Cancel(); return; }
        if (Text == _initialText) { Cancel(); return; }

        const NumberStyles style = NumberStyles.Float;

        // Accept local decimal conventions and invariant numbers, but never units or non-finite values.
        if (!(double.TryParse(Text, style, CultureInfo.CurrentCulture, out var value) ||
            double.TryParse(Text, style, CultureInfo.InvariantCulture, out value)) || !double.IsFinite(value))
        {
            Classes.Add("invalid");
            ToolTip.SetTip(this, $"Enter a number from {_parameter.EditMinimum:0.########} to {_parameter.EditMaximum:0.########}.");
            return;
        }

        _committing = true;
        try { _parameter.SetExactValue(Math.Clamp(value, _parameter.EditMinimum, _parameter.EditMaximum)); }
        finally { _committing = false; Cancel(); }
    }
    
    /// <summary>Restore the formatted value after cancel, stale revision, or commit.</summary>
    private void Cancel()
    {
        _editing = false;
        _revision = null;
        _initialText = null;
        Classes.Remove("invalid");
        Text = _parameter?.ValueText ?? "";
        ToolTip.SetTip(this, "Type an exact value. Enter applies; Escape cancels.");
    }
}
