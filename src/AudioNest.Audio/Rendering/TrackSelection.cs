using AudioNest.Domain;

namespace AudioNest.Audio;

/// <summary>Use the same mute and solo rules for preparation and mixing.</summary>
internal readonly struct TrackSelection
{
    // A muted solo still excludes non-solo tracks. Volume and clip count
    // are not selection criteria: a track plugin can generate audio on silence.
    private readonly bool _anySolo;

    public TrackSelection(AudioProject project)
    {
        foreach (var track in project.Tracks)
        {
            if (!track.Solo) continue;
            _anySolo = true;
            break;
        }
    }

    public bool Includes(AudioTrack track) => !track.Muted && (!_anySolo || track.Solo);
}
