using AudioNest.Hardware;
using SoundFlow.Abstracts;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Components;
using SoundFlow.Interfaces;
using SoundFlow.Structs;

namespace AudioNest.Hardware.SoundFlow;

// These wrappers keep native device/component lifetimes behind the hardware contracts.
public sealed partial class SoundFlowBackend
{
    private sealed class CallbackSource : SoundComponent
    {
        private readonly RenderAudio _render;

        public CallbackSource(AudioEngine engine, AudioFormat format, RenderAudio render) : base(engine, format)
        {
            _render = render;
            if (format.Channels == 2) Volume = MathF.Sqrt(2);
        }

        protected override void GenerateAudio(Span<float> buffer, int channels) => _render(buffer);
    }

    private sealed class Output(AudioPlaybackDevice device, CallbackSource source) : IAudioOutput
    {
        public void Start() => device.Start();
        public void Stop() => device.Stop();

        public void Dispose()
        {
            device.Stop();
            device.MasterMixer.RemoveComponent(source);
            source.Dispose();
            device.Dispose();
        }
    }

    private sealed class Recording(AudioCaptureDevice device, Recorder recorder, AudioPeakMeter meter, RecordingPreview preview,
        AudioProcessCallback observe) : IAudioRecording
    {
        private bool _stopped;
        public AudioPeakMeter InputMeter => meter;
        public RecordingPreview Preview => preview;

        public void Stop()
        {
            if (_stopped) return;
            _stopped = true;
            // Quiesce the callback before finalizing the encoder or stream.
            device.Stop();
            device.OnAudioProcessed -= observe;
            meter.Clear();
            try
            {
                var result = recorder.StopRecording();
                if (result.IsFailure) throw new IOException($"Cannot finalize recording: {result.Error}");
            }
            finally
            {
                recorder.Dispose();
                device.Dispose();
            }
        }

        public void Dispose() => Stop();
    }
}
