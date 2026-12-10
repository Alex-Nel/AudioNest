namespace AudioNest.Hardware;

/// <summary>Supported file formats for encoded audio output.</summary>
public enum AudioFileFormat { Wav, Mp3, Aac, Ogg, Flac }

/// <summary>Display name and file extension associated with an export format.</summary>
public sealed record AudioFileType(AudioFileFormat Format, string Name, string Extension)
{
    // Keep picker choices and their order in one place for all export dialogs.
    public static IReadOnlyList<AudioFileType> All { get; } =
    [
        new(AudioFileFormat.Mp3, "MP3", "mp3"),
        new(AudioFileFormat.Wav, "WAV", "wav"),
        new(AudioFileFormat.Aac, "AAC", "aac"),
        new(AudioFileFormat.Ogg, "OGG", "ogg"),
        new(AudioFileFormat.Flac, "FLAC", "flac")
    ];

    /// <summary>Find the picker metadata for an encoded file format.</summary>
    public static AudioFileType For(AudioFileFormat format) => All.First(t => t.Format == format);
}

/// <summary>Streaming encoder that accepts interleaved floating-point PCM blocks.</summary>
public interface IAudioFileEncoder : IDisposable
{
    /// <summary>Append samples in the format specified when the encoder was opened.</summary>
    void Write(Span<float> samples);
}
