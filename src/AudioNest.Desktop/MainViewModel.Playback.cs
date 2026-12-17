using System.ComponentModel;
using AudioNest.Audio;
using AudioNest.Domain;

namespace AudioNest.Desktop;

// UI polling observes transport time; only the audio callback advances playback.
public sealed partial class MainViewModel
{
    private int _waveformRevision;
    private Exception? _lastReadError;

    /// <summary>Poll transport and recording previews for lightweight UI updates and meter decay.</summary>
    public void Tick()
    {
        var revision = _engine.Waveforms.WaveformRevision;
        if (_waveformRevision != revision)
        {
            _waveformRevision = revision;
            TimelineChanged?.Invoke();
        }

        var transport = _engine.Transport.State;
        if (transport.ReadError != _lastReadError)
        {
            _lastReadError = transport.ReadError;
            if (_lastReadError is not null) ReportError(_lastReadError);
        }

        var waiting = transport.WaitingForAudio;
        if (waiting != _waitingForAudio || _progress is not null)
        {
            _waitingForAudio = waiting;
            _progress?.Refresh();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusBarText)));
        }

        if (IsRecording)
        {
            LiveRecording = _engine.Recording.Snapshot();
            if (!IsBusy && _engine.Recording.ShouldStop) _ = StopAsync();
            else if (!IsBusy && LiveRecording is { } capture)
            {
                var remaining = (_engine.Recording.FrameLimit - capture.Frames) / capture.SampleRate;
                if (remaining <= 60 || capture.PreviewGap)
                {
                    _status = remaining <= 60 ? $"Recording will stop in {remaining} s."
                        : "Recording continues. Preview fell behind; the waveform will be rebuilt on stop.";
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusBarText)));
                }
            }
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimelineWidth)));
            TimelineChanged?.Invoke();
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PositionText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlayLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PositionFramesText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanPlay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanPause)));

        // Peak meters sample accumulated callback peaks and decay between UI ticks.
        _outputPeak = Math.Max(_engine.Transport.ReadOutputPeak(), _outputPeak * 0.78f);
        _inputPeak = IsRecording ? Math.Max(_engine.Recording.ReadInputPeak(), _inputPeak * 0.78f) : 0;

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
        if (CanPause) { Pause(); return; }
        if (!CanPlay) return;
        try
        {
            _engine.Transport.Play();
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
        if (!CanPause) return;
        try
        {
            _engine.Transport.Pause();
            _outputPeak = 0;
            Notify();
        }
        catch (Exception ex) { ReportError(ex); }
    }

    public void SkipToStart() => Seek(0);
    public void SkipToEnd() => Seek(Project.Duration);

    /// <summary>Stop transport or finalize and import the current recording.</summary>
    public async Task StopAsync()
    {
        if (!CanStop) return;
        if (!IsRecording)
        {
            try
            {
                _engine.Transport.Stop();
                _outputPeak = 0;
                Notify();
            }
            catch (Exception ex) { ReportError(ex); }
            return;
        }

        await RunAsync(async token =>
        {
            var path = _engine.Recording.State.Take?.Path;
            var automatic = _engine.Recording.ShouldStop;
            RecordingTake take;
            try { take = await _engine.Recording.StopAsync(); }
            catch (Exception error) { throw new IOException($"{error.Message} Check the take at {path}", error); }
            finally
            {
                _inputPeak = 0;
                LiveRecording = null;
            }
            _progress = new("Importing take");
            try
            {
                await _audioSession.ImportAsync(take.Path, take.TrackId, take.Start, Path.GetFileNameWithoutExtension(take.Path),
                    token, _progress);
            }
            catch (Exception error) { throw new IOException($"{error.Message} Original take: {take.Path}", error); }
            _status = automatic ? "Recording stopped automatically. Take finalized and added."
                : "Recording added. The original take is preserved.";
        });
    }

    /// <summary>Capture at the project sample rate, independent of the track's playback layout.</summary>
    public void Record()
    {
        if (!CanEdit) return;
        try
        {
            _preview?.Cancel();
            _outputPeak = _inputPeak = 0;
            if (SelectedTrackId is null) { AddTrack(TrackChannelLayout.Stereo, Record); return; }
            var devices = AudioDevices.Current;
            var format = Format with { Channels = devices.MonoInput ? 1 : 2 };
            _engine.Recording.Start(_workspace, SelectedTrackId.Value, format, devices.Input?.Id);
            LiveRecording = _engine.Recording.Snapshot();
            _status = "Recording microphone. Press Stop to finish. Live monitoring is off.";
            Notify();
        }
        catch (Exception ex) { ReportError(ex); }
    }
}
