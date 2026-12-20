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

        /// <summary>Prepare a callback-backed source with SoundFlow's stereo gain compensation.</summary>
        public CallbackSource(AudioEngine engine, AudioFormat format, RenderAudio render) : base(engine, format)
        {
            _render = render;
            if (format.Channels == 2) Volume = MathF.Sqrt(2);
        }

        /// <summary>Fill a device block directly from the prepared application render callback.</summary>
        protected override void GenerateAudio(Span<float> buffer, int channels) => _render(buffer);
    }

    private sealed class Output(AudioPlaybackDevice device, CallbackSource source) : IAudioOutput
    {
        /// <summary>Start requesting output blocks from the device.</summary>
        public void Start() => device.Start();

        /// <summary>Quiesce callbacks before the transport changes its render state.</summary>
        public void Stop() => device.Stop();

        /// <summary>Stop callbacks, detach the source, and release native playback resources.</summary>
        public void Dispose()
        {
            try
            {
                device.Stop();
                device.MasterMixer.RemoveComponent(source);
            }
            finally
            {
                // A disconnected device can fail to stop or detach its source.
                try { source.Dispose(); }
                finally { device.Dispose(); }
            }
        }
    }

    private sealed class Recording(AudioCaptureDevice device, TakeWriter writer, AudioPeakMeter meter, RecordingPreview preview, AudioProcessCallback observe) : IAudioRecording
    {
        private bool _stopped;
        public AudioPeakMeter InputMeter => meter;
        public RecordingPreview Preview => preview;
        public bool ShouldStop => writer.ShouldStop;
        public WriterMetrics Writer => writer.Metrics;
        public long FrameLimit => writer.FrameLimit;

        /// <summary>Stop input callbacks, finalize the recording, and release native resources once.</summary>
        public void Stop()
        {
            if (_stopped) return;
            _stopped = true;
            // Quiesce the callback before finalizing the encoder or stream.
            try { device.Stop(); }
            finally
            {
                device.OnAudioProcessed -= observe;
                meter.Clear();
                try { device.Dispose(); }
                finally { writer.Dispose(); }
            }
        }

        /// <summary>Finalize an active recording when its owner is disposed.</summary>
        public void Dispose() => Stop();
    }
}
