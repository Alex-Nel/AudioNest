namespace AudioNest.Hardware;

public enum AudioFileFormat { Wav, Mp3, Aac, Ogg, Flac }

public sealed record AudioFileType(AudioFileFormat Format, string Name, string Extension)
{
    public static IReadOnlyList<AudioFileType> All { get; } =
    [
        new(AudioFileFormat.Mp3, "MP3", "mp3"),
        new(AudioFileFormat.Wav, "WAV", "wav"),
        new(AudioFileFormat.Aac, "AAC", "aac"),
        new(AudioFileFormat.Ogg, "OGG", "ogg"),
        new(AudioFileFormat.Flac, "FLAC", "flac")
    ];
    public static AudioFileType For(AudioFileFormat format) => All.First(t => t.Format == format);
}

public interface IAudioFileEncoder : IDisposable
{
    void Write(Span<float> samples);
}
