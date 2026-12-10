using System.ComponentModel;
using AudioNest.Hardware;

namespace AudioNest.Desktop;

// UI polling observes transport time; only the audio callback advances playback.
public sealed partial class MainViewModel
{
    /// <summary>Poll transport and recording previews for lightweight UI updates and meter decay.</summary>
    public void Tick()
    {
        if (IsRecording)
        {
            LiveRecording = _recording!.Preview.Snapshot();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimelineWidth)));
            TimelineChanged?.Invoke();
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PositionText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlayLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PositionFramesText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanPlay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanPause)));

        // Peak meters sample accumulated callback peaks and decay between UI ticks.
        _outputPeak = Math.Max(_transport.OutputMeter.ReadAndReset(), _outputPeak * 0.78f);
        _inputPeak = IsRecording ? Math.Max(_recording!.InputMeter.ReadAndReset(), _inputPeak * 0.78f) : 0;

        if (_outputPeak < 0.0001f) _outputPeak = 0;
        if (_inputPeak < 0.0001f) _inputPeak = 0;

        foreach (var property in new[] { nameof(OutputLevel), nameof(InputLevel), nameof(OutputMeterText),
            nameof(InputMeterText), nameof(OutputDecibels), nameof(InputDecibels) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));

        ClockChanged?.Invoke();
    }

    /// <summary>Convert amplitude to a clamped -60–0 dB meter position.</summary>
    private static double MeterLevel(float peak) => peak <= 0 ? 0 : Math.Clamp((20 * Math.Log10(peak) + 60) / 60, 0, 1);
    /// <summary>Format a peak amplitude in dBFS for accessible UI labels.</summary>
    private static string Decibels(float peak) => peak <= 0 ? "−∞ dBFS" : $"{20 * Math.Log10(peak):0.0} dBFS";

    /// <summary>Toggle transport playback while respecting busy and plugin-error states.</summary>
    public void Play()
    {
        if (!CanEdit || (!_transport.IsPlaying && _pluginPreparationFailed)) return;
        try
        {
            if (_transport.IsPlaying) _transport.Pause();
            else _transport.Play();
            Notify();
        }
        catch (Exception ex) { ReportError(ex); }
    }

    public void StartPlayback()
    {
        if (CanPlay) Play();
    }

    public void Pause()
    {
        if (CanEdit)
        {
            _transport.Pause();
            _outputPeak = 0;
            Notify();
        }
    }

    public void SkipToStart() => Seek(0);
    public void SkipToEnd() => Seek(Project.Duration);

    /// <summary>Stop transport or finalize and import the current recording.</summary>
    public async Task StopAsync()
    {
        if (IsBusy) return;
        if (_recording is null)
        {
            _transport.Stop();
            _outputPeak = 0;
            Notify();
            return;
        }

        var recording = _recording;
        var path = _recordingPath!;
        var track = _recordingTrack;
        var at = _recordingStart;

        await RunAsync(async () =>
        {
            // Finalize the take before decoding it into the normal non-destructive media path.
            try { await Task.Run(recording.Stop); }
            finally
            {
                _recording = null;
                _inputPeak = 0;
                LiveRecording = null;
            }
            await ImportCoreAsync(path, track, at);
            _status = "Recording added. The original take is preserved.";
        });
    }

    /// <summary>Start a mono microphone take in project-owned media storage.</summary>
    public void Record()
    {
        if (!CanEdit) return;
        try
        {
            _transport.Pause();
            _outputPeak = _inputPeak = 0;
            if (SelectedTrackId is null) AddTrack();
            Directory.CreateDirectory(_workspace);
            _recordingPath = Path.Combine(_workspace, $"Take-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.wav");
            _recordingStart = Position;
            _recordingTrack = SelectedTrackId!.Value;
            // Mono capture avoids assuming a stereo microphone; decode normalizes for the project.
            _recording = _backend.StartRecording(new PcmFormat(Project.SampleRate, 1), _recordingPath, AudioDevices.Current.Input?.Id);
            LiveRecording = _recording.Preview.Snapshot();
            _status = "Recording microphone. Press Stop to finish. Live monitoring is off.";
            Notify();
        }
        catch (Exception ex) { ReportError(ex); }
    }
}
