using AudioNest.Audio.Effects;
using AudioNest.Domain;

namespace AudioNest.Audio;

// Only the rendering thread mutates the processors. Reuse checks read immutable
// descriptions and identities, never processor state, scratch or sample values.
internal sealed record PreparedClip(AudioClip Clip, IAudioSource Source, IAudioProcessor[] Effects,
    EffectSpec[] Descriptions, float Left, float Right, bool FoldInput)
{
    public IRealtimeAudioReader Realtime { get; } = Source.Realtime;
    public IOfflineAudioReader Offline { get; } = Source.Offline;
}

internal sealed record PreparedTrack(Guid Id, PreparedClip[] Clips, IAudioProcessor[] Effects,
    EffectSpec[] Descriptions, float Left, float Right, bool Mono, float Volume);

internal sealed record PreparedGraph(PreparedTrack[] Tracks, PreparedClip[] ReservableInputs,
    IReadOnlyDictionary<(Guid Id, bool Track, int Slot), NormalizationResult> Analyses,
    int NormalizationAnalysisCount);

internal sealed record NormalizationResult(PreparedClip[] Clips, bool Mono, float Volume,
    EffectSpec[] Prefix, double Peak, long Duration)
{
    public bool Matches(PreparedClip[] clips, bool mono, float volume, EffectSpec[] prefix, bool track, long duration)
    {
        if (Mono != mono || Volume != volume || Clips.Length != clips.Length ||
            (track && Duration != duration) || !Prefix.AsSpan().SequenceEqual(prefix)) return false;
        for (var i = 0; i < clips.Length; i++)
        {
            var a = Clips[i];
            var b = clips[i];
            if (!ReferenceEquals(a.Source, b.Source) || a.FoldInput != b.FoldInput ||
                a.Clip.SourceOffset != b.Clip.SourceOffset || a.Clip.Length != b.Clip.Length ||
                a.Clip.Volume != b.Clip.Volume) return false;
            if (track && (a.Clip.Start != b.Clip.Start || a.Clip.Pan != b.Clip.Pan ||
                !a.Descriptions.AsSpan().SequenceEqual(b.Descriptions))) return false;
        }
        return true;
    }
}
