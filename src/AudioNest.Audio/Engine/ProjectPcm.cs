using AudioNest.Domain;
using AudioNest.Hardware;

namespace AudioNest.Audio;

/// <summary>Internal editing format, independent of capture, track layout and output device.</summary>
public static class ProjectPcm
{
    private const int Channels = 2;
    public const int BytesPerFrame = Channels * sizeof(float);

    public static PcmFormat AtRate(int sampleRate) => new(sampleRate, Channels);

    public static PcmFormat MixFormat(this AudioProject project) => AtRate(project.SampleRate);
}
