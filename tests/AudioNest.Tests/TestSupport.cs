using AudioNest.Audio;
using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Tests;

// Small deterministic project/media builders shared by domain, DSP and headless UI tests.
internal static class TestProjects
{
    public static readonly Guid AssetId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    public static AudioProject Create(long length = 10, long start = 0) => new()
    {
        Assets = [new AudioAsset(AssetId, "source.wav", length)],
        Tracks = [new AudioTrack { Clips = [new AudioClip { AssetId = AssetId, Start = start, Length = length }] }]
    };

    public static AudioBuffer Buffer(int frames = 10, float value = 0.25f, int sampleRate = 48000) =>
        new(new DecodedAudio(new PcmFormat(sampleRate, 2), Enumerable.Repeat(value, frames * 2).ToArray()));

    public static string WriteWave(string directory, int frames = 10)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "source.wav");
        WaveExporter.Export(new RenderPlan(Create(frames), _ => Buffer(frames)), path);
        return path;
    }
}

internal sealed class TempDirectory : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AudioNest.Tests", Guid.NewGuid().ToString("N"));
    public TempDirectory() => Directory.CreateDirectory(Path);
    public void Dispose() => Directory.Delete(Path, true); // Only this test's unique directory.
}

// No physical devices: tests explicitly pull callback frames and inject decoder/device failures.
internal sealed class FakeBackend : IAudioBackend
{
    public FakeOutput? Output { get; private set; }
    public bool FailDecode { get; set; }
    public bool FailOutput { get; set; }
    public int OutputOpens { get; private set; }
    public int RecordingStops { get; private set; }
    public int DecodedFrames { get; set; } = 10;
    public int DecodeCalls { get; private set; }
    public Func<string, PcmFormat, DecodedAudio>? DecodeAudio { get; set; }
    public PcmFormat? OutputFormat { get; private set; }
    public PcmFormat? RecordingFormat { get; private set; }
    public string? OutputDeviceId { get; private set; }
    public string? InputDeviceId { get; private set; }
    public IReadOnlyList<AudioDevice> OutputDevices { get; set; } = [new("0", "Test output", true)];
    public IReadOnlyList<AudioDevice> InputDevices { get; set; } = [new("0", "Test input", true)];
    public bool FailEnumeration { get; set; }
    public int InputEnumerations { get; private set; }
    public int OutputEnumerations { get; private set; }
    public FakeRecording? Recording { get; private set; }
    public IReadOnlyList<AudioDevice> GetOutputDevices()
    {
        OutputEnumerations++;
        if (FailEnumeration) throw new InvalidOperationException("Test enumeration failure.");
        return OutputDevices;
    }
    public IReadOnlyList<AudioDevice> GetInputDevices()
    {
        InputEnumerations++;
        if (FailEnumeration) throw new InvalidOperationException("Test enumeration failure.");
        return InputDevices;
    }
    public DecodedAudio Decode(string path, PcmFormat targetFormat, CancellationToken cancellationToken = default)
    {
        DecodeCalls++;
        if (FailDecode) throw new InvalidDataException("Test decode failure.");
        if (DecodeAudio is not null) return DecodeAudio(path, targetFormat);
        return new DecodedAudio(targetFormat, Enumerable.Range(0, DecodedFrames * targetFormat.Channels)
            .Select(i => 0.5f * MathF.Sin(i / (float)targetFormat.Channels * 0.04f)).ToArray());
    }
    public IAudioOutput OpenOutput(PcmFormat format, RenderAudio render, string? deviceId = null)
    {
        if (FailOutput) throw new InvalidOperationException("Test device unavailable.");
        if (deviceId is not null && OutputDevices.Count(d => d.Id == deviceId) != 1)
            throw new InvalidOperationException("Selected test output is unavailable.");
        OutputOpens++;
        OutputFormat = format;
        OutputDeviceId = deviceId;
        return Output = new FakeOutput(render, format.Channels);
    }
    public IAudioRecording StartRecording(PcmFormat format, string path, string? deviceId = null)
    {
        if (deviceId is not null && InputDevices.Count(d => d.Id == deviceId) != 1)
            throw new InvalidOperationException("Selected test input is unavailable.");
        RecordingFormat = format;
        InputDeviceId = deviceId;
        File.WriteAllText(path, "fake recording decoded by fake backend");
        return Recording = new FakeRecording(() => RecordingStops++, format);
    }
    public void Dispose() { }
    public IAudioFileEncoder OpenEncoder(string path, PcmFormat format, AudioFileFormat fileFormat) =>
        throw new NotSupportedException("Fake backend only exports through the managed WAV writer.");

    public sealed class FakeOutput(RenderAudio render, int channels) : IAudioOutput
    {
        public bool Started { get; private set; }
        public int Stops { get; private set; }
        public void Start() => Started = true;
        public void Stop() { Started = false; Stops++; }
        public void Pull(Span<float> output) { output.Clear(); if (Started) render(output); }
        public float[] Pull(int frames)
        {
            var output = new float[frames * channels];
            Pull(output);
            return output;
        }
        public void Dispose() => Stop();
    }
    public sealed class FakeRecording(Action stop, PcmFormat format) : IAudioRecording
    {
        private bool _stopped;
        public AudioPeakMeter InputMeter { get; } = new();
        public RecordingPreview Preview { get; } = new(format);
        public WriterMetrics Writer { get; set; }
        public Exception? StopError { get; set; }
        public void Stop()
        {
            if (_stopped) return;
            _stopped = true;
            stop();
            if (StopError is not null) throw StopError;
        }
        public void Dispose() => Stop();
    }
}
