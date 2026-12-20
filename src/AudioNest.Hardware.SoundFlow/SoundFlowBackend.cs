using AudioNest.Hardware;
using SoundFlow.Abstracts;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Structs;
using SoundFlow.Interfaces;

namespace AudioNest.Hardware.SoundFlow;

/// <summary>
/// SoundFlow/MiniAudio adapter. Native initialization is lazy.
/// Codec conversion and native session ownership are in the companion files.
/// </summary>
public sealed partial class SoundFlowBackend : IAudioBackend, IAudioDecoderFactory
{
    private MiniAudioEngine? _engine;
    private readonly Lock _codecGate = new();
    public bool SupportsParallelDecoding => true;

    // Device enumeration and session creation initialize the native engine on first use.
    private MiniAudioEngine Engine
    {
        get { lock (_codecGate) return _engine ??= new MiniAudioEngine(); }
    }

    /// <summary>Refresh and expose available playback devices through hardware contracts.</summary>
    public IReadOnlyList<Hardware.AudioDevice> GetOutputDevices()
    {
        Engine.UpdateAudioDevicesInfo();
        return Map(Engine.PlaybackDevices);
    }

    /// <summary>Refresh and expose available capture devices through hardware contracts.</summary>
    public IReadOnlyList<Hardware.AudioDevice> GetInputDevices()
    {
        Engine.UpdateAudioDevicesInfo();
        return Map(Engine.CaptureDevices);
    }

    /// <summary>Copy persistent native identities before any later enumeration invalidates pointers.</summary>
    private Hardware.AudioDevice[] Map(DeviceInfo[] devices) =>
        devices.Select(d => new Hardware.AudioDevice(AudioDeviceIdentity.Create(Engine.ActiveBackend, d), d.Name, d.IsDefault)).ToArray();

    /// <summary>Resolve the requested input or output device against a fresh enumeration.</summary>
    private DeviceInfo? Select(bool input, string? deviceId)
    {
        Engine.UpdateAudioDevicesInfo();
        var devices = input ? Engine.CaptureDevices : Engine.PlaybackDevices;

        if (devices.Length == 0) throw new InvalidOperationException($"No {(input ? "input" : "output")} audio device is available.");

        // With no explicit choice, prefer the system default and fall back to the first device.
        if (deviceId is null) return devices.FirstOrDefault(d => d.IsDefault, devices[0]);

        var matches = devices.Where(d => AudioDeviceIdentity.Create(Engine.ActiveBackend, d) == deviceId).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException("The selected audio device is unavailable or ambiguous. Choose a device in Edit → Input/Output Devices.");
        return matches[0];
    }

    /// <summary>Translate supported PCM clocks and layouts to native float audio format.</summary>
    private static AudioFormat Convert(PcmFormat format)
    {
        format.Validate();
        return new AudioFormat
        {
            Format = SampleFormat.F32,
            SampleRate = format.SampleRate,
            Channels = format.Channels,
            Layout = AudioFormat.GetLayoutFromChannels(format.Channels)
        };
    }

    /// <summary>Open a playback device and attach the application's render callback as its source.</summary>
    public IAudioOutput OpenOutput(PcmFormat format, RenderAudio render, string? deviceId = null)
    {
        var nativeFormat = Convert(format);
        var device = Engine.InitializePlaybackDevice(Select(false, deviceId), nativeFormat);
        CallbackSource? source = null;
        try
        {
            source = new CallbackSource(Engine, nativeFormat, render);

            // SoundFlow's equal-power centered panning applies sqrt(0.5) per stage.
            // Compensate at the source and master so export and playback have unity gain.
            if (format.Channels == 2) device.MasterMixer.Volume = MathF.Sqrt(2);
            device.MasterMixer.AddComponent(source);

            return new Output(device, source);
        }

        // A partially created source must not leave the device open on failure.
        catch
        {
            try { source?.Dispose(); }
            finally { device.Dispose(); }
            throw;
        }
    }

    /// <summary>Start recording while publishing input peaks and a bounded waveform preview.</summary>
    public IAudioRecording StartRecording(PcmFormat format, string path, string? deviceId = null)
    {
        var device = Engine.InitializeCaptureDevice(Select(true, deviceId), Convert(format));
        var meter = new AudioPeakMeter();
        var preview = new RecordingPreview(format);

        TakeWriter? writer = null;
        AudioProcessCallback observe = (samples, _) =>
        {
            samples = samples[..writer!.Append(samples)];
            meter.Measure(samples);
            preview.Append(samples);
        };

        try
        {
            writer = new TakeWriter(path, format);
            device.OnAudioProcessed += observe;
            device.Start();
            return new Recording(device, writer, meter, preview, observe);
        }

        // Undo subscriptions and native resources in reverse order if startup fails.
        catch
        {
            device.OnAudioProcessed -= observe;
            try { device.Dispose(); }
            finally { writer?.Dispose(); }
            throw;
        }
    }

    /// <summary>Release the lazily created native engine when the backend is disposed.</summary>
    public void Dispose()
    {
        _engine?.Dispose();
        _engine = null;
    }
}
