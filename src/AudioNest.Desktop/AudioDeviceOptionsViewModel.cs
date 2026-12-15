using System.ComponentModel;
using AudioNest.Application;
using AudioNest.Hardware;

namespace AudioNest.Desktop;

public sealed record AudioDeviceChoice(string? Id, string Name, bool Available = true)
{
    public override string ToString() => Available ? Name : $"{Name} (unavailable or ambiguous)";
    public AudioDevicePreference? Preference => Id is null ? null : new(Id, Name);
}

/// <summary>Detached device draft. Enumeration opens no playback/capture sessions; Apply is explicit.</summary>
public sealed class AudioDeviceOptionsViewModel : INotifyPropertyChanged
{
    private readonly IAudioDeviceProvider _backend;
    private readonly AudioDeviceSettings _original;
    private readonly Func<AudioDeviceSettings, string?> _apply;
    private readonly Func<bool> _canEdit;
    private readonly string? _loadError;
    private string? _refreshError;
    private AudioDeviceChoice? _input;
    private AudioDeviceChoice? _output;
    private bool _monoInput;
    private bool _monoOutput;
    public IReadOnlyList<AudioDeviceChoice> Inputs { get; private set; } = [];
    public IReadOnlyList<AudioDeviceChoice> Outputs { get; private set; } = [];
    public string Error { get; private set; } = "";
    public AudioDeviceChoice? Input { get => _input; set { _input = value; Changed(); } }
    public AudioDeviceChoice? Output { get => _output; set { _output = value; Changed(); } }
    public bool MonoInput { get => _monoInput; set { _monoInput = value; Changed(); } }
    public bool MonoOutput { get => _monoOutput; set { _monoOutput = value; Changed(); } }
    public bool CanApply => _canEdit() && _loadError is null && _refreshError is null &&
        Input is { Available: true } && Output is { Available: true } &&
        (Input.Id != _original.Input?.Id || Output.Id != _original.Output?.Id ||
         MonoInput != _original.MonoInput || MonoOutput != _original.MonoOutput);

    public AudioDeviceOptionsViewModel(IAudioDeviceProvider backend, AudioDeviceSettings current,
        Func<AudioDeviceSettings, string?> apply, Func<bool> canEdit, string? loadError = null)
    {
        _backend = backend;
        _original = current;
        _monoInput = current.MonoInput;
        _monoOutput = current.MonoOutput;
        _apply = apply;
        _canEdit = canEdit;
        _loadError = loadError;
        Refresh();
    }

    public void Refresh()
    {
        var input = Input?.Preference ?? _original.Input;
        var output = Output?.Preference ?? _original.Output;
        // Preserve a deliberate System default draft, rather than reselecting saved hardware.
        if (Input is { Id: null }) input = null;
        if (Output is { Id: null }) output = null;
        var errors = new List<string>();
        IReadOnlyList<AudioDeviceChoice> Choices(bool capture, AudioDevicePreference? selected)
        {
            IReadOnlyList<AudioDevice> devices = [];
            try { devices = capture ? _backend.GetInputDevices() : _backend.GetOutputDevices(); }
            catch (Exception ex) { errors.Add($"Cannot list {(capture ? "input" : "output")} devices: {ex.Message}"); }
            var defaultName = devices.FirstOrDefault(d => d.IsDefault)?.Name;
            var choices = new List<AudioDeviceChoice> { new(null, defaultName is null ? "System default" : $"System default ({defaultName})") };
            foreach (var device in devices)
            {
                var unique = devices.Count(d => d.Id == device.Id) == 1;
                choices.Add(new(device.Id, device.Name, unique));
            }
            if (selected is not null && choices.All(c => c.Id != selected.Id))
                choices.Add(new(selected.Id, selected.Name, false));
            return choices;
        }
        Inputs = Choices(true, input);
        Outputs = Choices(false, output);
        _input = Inputs.First(c => c.Id == input?.Id);
        _output = Outputs.First(c => c.Id == output?.Id);
        _refreshError = errors.Count == 0 ? null : string.Join("\n", errors);
        Error = _loadError ?? _refreshError ?? "";
        Changed();
    }

    public bool Apply()
    {
        if (!CanApply) return false;
        Error = _apply(new(Input!.Preference, Output!.Preference, MonoInput, MonoOutput)) ?? "";
        Changed();
        return Error.Length == 0;
    }

    public string Availability => string.Join("\n", new[] { Input, Output }
        .Where(c => c is { Available: false }).Select(c => $"{c!.Name} is unavailable or ambiguous. Refresh or choose System default."));
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
