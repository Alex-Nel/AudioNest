using System.ComponentModel;
using AudioNest.Audio;
using AudioNest.Domain;

namespace AudioNest.Desktop;

// UI polling observes transport time; only the audio callback advances playback.
public sealed partial class MainViewModel
{
    private int _waveformRevision;
    private Exception? _lastReadError;
    private long _shownPosition;
    private bool _shownPlaying;
    private long _remainingSeconds = long.MaxValue;
    private bool _previewGap;

    // These event arguments are immutable and shared across UI ticks and editors.
    private static readonly PropertyChangedEventArgs StatusChanged = new(nameof(Status));
    private static readonly PropertyChangedEventArgs StatusBarChanged = new(nameof(StatusBarText));
    private static readonly PropertyChangedEventArgs WidthChanged = new(nameof(TimelineWidth));
    private static readonly PropertyChangedEventArgs TimeChanged = new(nameof(PositionText));
    private static readonly PropertyChangedEventArgs FramesChanged = new(nameof(PositionFramesText));
    private static readonly PropertyChangedEventArgs LabelChanged = new(nameof(PlayLabel));
    private static readonly PropertyChangedEventArgs PlayChanged = new(nameof(CanPlay));
    private static readonly PropertyChangedEventArgs PauseChanged = new(nameof(CanPause));
    private static readonly PropertyChangedEventArgs[] OutputChanges =
        [new(nameof(OutputLevel)), new(nameof(OutputMeterText)), new(nameof(OutputDecibels))];
    private static readonly PropertyChangedEventArgs[] InputChanges =
        [new(nameof(InputLevel)), new(nameof(InputMeterText)), new(nameof(InputDecibels))];

    private void NotifyStatus()
    {
        PropertyChanged?.Invoke(this, StatusChanged);
        PropertyChanged?.Invoke(this, StatusBarChanged);
    }

    public bool StopAtProjectEnd
    {
        get => _engine.Transport.StopAtProjectEnd;
        set
        {
            if (StopAtProjectEnd == value) return;
            _engine.Transport.StopAtProjectEnd = value;
            Notify();
        }
    }

    private void RefreshTransport(TransportState transport, bool resize = false)
    {
        if (_shownPosition != transport.Position)
        {
            // Grow into the timeline's five-second margin without relayout on every tick.
            if (transport.Position > transport.Duration && transport.SampleRate > 0)
                resize |= _shownPosition / transport.SampleRate != transport.Position / transport.SampleRate;
            else if (_shownPosition > transport.Duration) resize = true;
            _shownPosition = transport.Position;
            PropertyChanged?.Invoke(this, TimeChanged);
            PropertyChanged?.Invoke(this, FramesChanged);
            ClockChanged?.Invoke();
        }
        if (resize) PropertyChanged?.Invoke(this, WidthChanged);
        if (_shownPlaying != transport.IsPlaying)
        {
            _shownPlaying = transport.IsPlaying;
            PropertyChanged?.Invoke(this, LabelChanged);
            PropertyChanged?.Invoke(this, PlayChanged);
            PropertyChanged?.Invoke(this, PauseChanged);
        }
        if (_waitingForAudio != transport.WaitingForAudio)
        {
            _waitingForAudio = transport.WaitingForAudio;
            NotifyStatus();
        }
    }

    private void SetPeak(ref float peak, float value, PropertyChangedEventArgs[] changes)
    {
        if (value < .0001f) value = 0;
        if (peak == value) return;
        peak = value;
        foreach (var change in changes) PropertyChanged?.Invoke(this, change);
    }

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

        RefreshTransport(transport);
        RefreshJobProgress();

        if (IsRecording)
        {
            var snapshot = _engine.Recording.Snapshot();
            if (!ReferenceEquals(snapshot, LiveRecording))
            {
                LiveRecording = snapshot;
                PropertyChanged?.Invoke(this, WidthChanged);
                TimelineChanged?.Invoke();
            }
            if (!IsBusy && _engine.Recording.ShouldStop) _ = StopAsync();
            else if (!IsBusy && LiveRecording is { } capture)
            {
                var remaining = (_engine.Recording.FrameLimit - capture.Frames) / capture.SampleRate;
                if ((remaining <= 60 && remaining != _remainingSeconds) || capture.PreviewGap != _previewGap)
                {
                    _remainingSeconds = remaining;
                    _previewGap = capture.PreviewGap;
                    _status = remaining <= 60 ? $"Recording will stop in {remaining} s."
                        : "Recording continues. Preview fell behind; the waveform will be rebuilt on stop.";
                    NotifyStatus();
                }
            }
        }

        // Peak meters sample accumulated callback peaks and decay between UI ticks.
        SetPeak(ref _outputPeak, Math.Max(_engine.Transport.ReadOutputPeak(), _outputPeak * .78f), OutputChanges);
        SetPeak(ref _inputPeak, IsRecording ? Math.Max(_engine.Recording.ReadInputPeak(), _inputPeak * .78f) : 0, InputChanges);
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
            RefreshTransport(_engine.Transport.State, resize: true);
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
            SetPeak(ref _outputPeak, 0, OutputChanges);
            RefreshTransport(_engine.Transport.State);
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
                SetPeak(ref _outputPeak, 0, OutputChanges);
                RefreshTransport(_engine.Transport.State, resize: true);
            }
            catch (Exception ex) { ReportError(ex); }
            return;
        }

        await RunAsync("Finalizing recording", async token =>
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
            _status = "Importing recorded audio… (Esc to cancel)";
            NotifyStatus();
            _progress = new("Importing recorded audio");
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
            _remainingSeconds = long.MaxValue;
            _previewGap = false;
            LiveRecording = _engine.Recording.Snapshot();
            _status = "Recording microphone. Press Stop to finish. Live monitoring is off.";
            Notify();
        }
        catch (Exception ex) { ReportError(ex); }
    }
}
