namespace AudioNest.Hardware;

/// <summary>SampleRate counts frames per second; Channels counts samples in each frame.</summary>
public readonly record struct PcmFormat(int SampleRate, int Channels)
{
    /// <summary>Reject sample clocks and channel counts unsupported by the audio pipeline.</summary>
    public void Validate()
    {
        if (SampleRate is < 8000 or > 192000 || Channels is < 1 or > 2)
            throw new ArgumentOutOfRangeException(nameof(PcmFormat), "Only mono/stereo 8–192 kHz PCM is supported.");
    }
}

/// <summary>Interleaved, normalized float PCM; ownership transfers to the caller.</summary>
public sealed record DecodedAudio(PcmFormat Format, float[] Samples)
{
    /// <summary>Count complete interleaved frames in the decoded buffer.</summary>
    public long FrameCount => Samples.LongLength / Format.Channels;
}

/// <summary>Backend-reported device identity and its system-default status.</summary>
public sealed record AudioDevice(string Id, string Name, bool IsDefault);

// Callbacks run on the device thread: no UI, I/O, blocking, or unbounded allocation.
public delegate void RenderAudio(Span<float> output);

public interface IAudioOutput : IDisposable
{
    /// <summary>Start requesting playback blocks from the render callback.</summary>
    void Start();
    // Return only after callbacks have quiesced; transport may then reset or replace their state.
    /// <summary>Stop playback and wait for in-flight render callbacks to finish.</summary>
    void Stop();
}

/// <summary>Live input capture with a meter and coarse waveform preview.</summary>
public interface IAudioRecording : IDisposable
{
    AudioPeakMeter InputMeter { get; }
    RecordingPreview Preview { get; }
    // Finalizes the output file and releases the input device.
    /// <summary>Finish recording and close its media file.</summary>
    void Stop();
}

/// <summary>
/// Replaceable boundary for devices and codecs. Framework/native types must stay in adapters.
/// Decode returns data in targetFormat, not the source file's rate or channel layout.
/// </summary>
public interface IAudioBackend : IDisposable
{
    /// <summary>Enumerate devices available for playback.</summary>
    IReadOnlyList<AudioDevice> GetOutputDevices();

    /// <summary>Enumerate devices available for recording.</summary>
    IReadOnlyList<AudioDevice> GetInputDevices();
    
    /// <summary>Open an output device that fills buffers using the supplied callback.</summary>
    IAudioOutput OpenOutput(PcmFormat format, RenderAudio render, string? deviceId = null);
    
    /// <summary>Capture microphone audio into a file in the requested format.</summary>
    IAudioRecording StartRecording(PcmFormat format, string path, string? deviceId = null);
    
    /// <summary>Read a media file as interleaved PCM in the target clock and layout.</summary>
    DecodedAudio Decode(string path, PcmFormat targetFormat, CancellationToken cancellationToken = default);
    
    /// <summary>Create a streaming encoder for the requested file and PCM formats.</summary>
    IAudioFileEncoder OpenEncoder(string path, PcmFormat format, AudioFileFormat fileFormat);
}
