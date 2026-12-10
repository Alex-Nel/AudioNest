using System.Windows.Input;

namespace AudioNest.Desktop;

/// <summary>UI action with live availability and explicit binding refresh.</summary>
public sealed class UiCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;

    /// <summary>Evaluate the optional availability predicate at invocation time.</summary>
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    
    /// <summary>Run the action only while it remains enabled.</summary>
    public void Execute(object? parameter) { if (CanExecute(parameter)) execute(); }
    
    /// <summary>Notify menus and controls that availability may have changed.</summary>
    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
