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

// An unchanged clip list can be reused as a unit when all its voices are
// immutable. Verify each distinct asset again: Open can replace PCM under
// the same IDs and an edit can substitute a freshly baked plugin source.
internal sealed class TrackInputs
{
    private readonly Dictionary<Guid, IAudioSource>? _sources;
    public PreparedClip[] Clips { get; }
    public Dictionary<Guid, PreparedClip> Stateful { get; } = [];
    public int StreamingCount { get; }
    public bool HasEffects { get; }

    public TrackInputs(PreparedClip[] clips, bool mono)
    {
        Clips = clips;
        var reusable = true;
        foreach (var clip in clips)
        {
            if (!clip.Realtime.AlwaysResident) StreamingCount++;
            HasEffects |= clip.Effects.Length != 0;
            if (!BuiltInEffectFactory.CanShare(clip.Effects)) Stateful.Add(clip.Clip.Id, clip);
            if (clip.Source is not (MemoryAudioSource or DiskPcm) || clip.FoldInput != mono) reusable = false;
        }
        if (!reusable || Stateful.Count != 0) return;

        _sources = [];
        foreach (var clip in clips) _sources.TryAdd(clip.Clip.AssetId, clip.Source);
    }

    public bool SourcesMatch(Func<Guid, AudioBuffer> resolve)
    {
        if (_sources is null) return false;
        foreach (var (id, source) in _sources)
            if (!ReferenceEquals(resolve(id).Source, source)) return false;
        return true;
    }
}

internal sealed record PreparedTrack(AudioTrack Track, TrackInputs Inputs, ClipSchedule Schedule, IAudioProcessor[] Effects,
    EffectSpec[] Descriptions, float Left, float Right, bool Mono, float Volume)
{
    public Guid Id => Track.Id;
    public PreparedClip[] Clips => Inputs.Clips;
    public Dictionary<Guid, PreparedClip> Stateful => Inputs.Stateful;
}

internal sealed record PreparedGraph(PreparedTrack[] Tracks, ClipSchedule ReservableInputs, ClipSchedule DiskVoices,
    IReadOnlyDictionary<(Guid Id, bool Track, int Slot), NormalizationResult> Analyses,
    int NormalizationAnalysisCount)
{
    public Dictionary<Guid, PreparedTrack> ById { get; } = Tracks.ToDictionary(t => t.Id);
}

internal sealed record NormalizationResult(PreparedClip[] Clips, bool Mono, float Volume,
    EffectSpec[] Prefix, double Peak, long Duration, long? CompleteEnd)
{
    // A truncated tail is specific to that project end. Once all tails fit,
    // changing the amount of trailing silence cannot change the peak.
    public bool Covers(long duration) => Duration == duration || duration >= CompleteEnd;

    public bool Matches(PreparedClip[] clips, bool mono, float volume, EffectSpec[] prefix, bool track, long duration)
    {
        if (Mono != mono || Volume != volume || Clips.Length != clips.Length ||
            (track && !Covers(duration)) || !Prefix.AsSpan().SequenceEqual(prefix)) return false;
        if (ReferenceEquals(Clips, clips)) return true;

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
