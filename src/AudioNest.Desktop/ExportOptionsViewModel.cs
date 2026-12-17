using System.ComponentModel;
using AudioNest.Hardware;

namespace AudioNest.Desktop;

/// <summary>A validated export destination and encoder format.</summary>
public sealed record ExportRequest(string Path, AudioFileFormat Format);

/// <summary>Keep export format, filename extension, and validation in sync.</summary>
public sealed class ExportOptionsViewModel(bool hasAudio, string suggestedName = "Mixdown") : INotifyPropertyChanged
{
    private string _path = SuggestedPath(suggestedName);
    private string? _destinationError;
    private AudioFileType _format = AudioFileType.For(AudioFileFormat.Mp3);
    public IReadOnlyList<AudioFileType> Formats => AudioFileType.All;

    public string Path
    {
        get => _path;
        set
        {
            _path = value;
            _destinationError = null;
            Changed();
        }
    }

    public AudioFileType SelectedFormat
    {
        get => _format;
        set
        {
            if (value is null) return;
            _format = value;
            _destinationError = null;
            // Changing format updates the suggested suffix but leaves an invalid path editable.
            try { if (!string.IsNullOrWhiteSpace(Path)) _path = System.IO.Path.ChangeExtension(Path, value.Extension); }
            catch (ArgumentException) { }
            Changed();
        }
    }

    /// <summary>Explain why the chosen mixdown cannot be written yet.</summary>
    public string Error
    {
        get
        {
            if (!hasAudio) return "Add audio before exporting.";
            if (_destinationError is not null) return _destinationError;
            try
            {
                if (string.IsNullOrWhiteSpace(Path)) return "Choose an output file.";
                var full = System.IO.Path.GetFullPath(Path);
                if (!Directory.Exists(System.IO.Path.GetDirectoryName(full))) return "The output folder does not exist.";
                if (Directory.Exists(full)) return "Choose a file, not a folder.";
                if (!string.Equals(System.IO.Path.GetExtension(full), "." + SelectedFormat.Extension, StringComparison.OrdinalIgnoreCase))
                    return $"Use a .{SelectedFormat.Extension} extension for this format.";
                return "";
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return "Invalid output file path."; }
        }
    }

    public bool CanExport => Error.Length == 0;

    internal void RejectDestination(string message)
    {
        _destinationError = message;
        Changed();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    private static string SuggestedPath(string name)
    {
        var safe = new string(name.Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (safe.Length == 0) safe = "Clip";
        // Prefix reserved device names so the suggestion is also usable on Windows.
        var stem = safe.Split('.')[0];
        if (new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(stem, StringComparer.OrdinalIgnoreCase))
            safe = "_" + safe;
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), safe + ".mp3");
    }
}
