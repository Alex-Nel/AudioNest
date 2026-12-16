using System.Collections.Immutable;
using AudioNest.Domain;

namespace AudioNest.Desktop;

/// <summary>UI-thread lookups for the current immutable track order, never a second editable model.</summary>
internal sealed class TimelineIndex
{
    private ImmutableArray<AudioTrack> _tracks = [];
    private readonly Dictionary<Guid, int> _rows = [];
    private readonly Dictionary<Guid, (int Row, int Column)> _clips = [];

    public void Update(ImmutableArray<AudioTrack> tracks)
    {
        // Save notifications and project-only changes keep the same track array.
        if (tracks == _tracks) return;

        _rows.Clear();
        _clips.Clear();
        for (var row = 0; row < tracks.Length; row++)
        {
            var track = tracks[row];
            _rows.Add(track.Id, row);
            for (var column = 0; column < track.Clips.Length; column++)
                _clips.Add(track.Clips[column].Id, (row, column));
        }

        _tracks = tracks;
    }

    public int Row(Guid id) => _rows.GetValueOrDefault(id, -1);

    public AudioTrack? Track(Guid? id) =>
        id is { } key && _rows.TryGetValue(key, out var row) ? _tracks[row] : null;

    public AudioClip? Clip(Guid? id) =>
        id is { } key && _clips.TryGetValue(key, out var at) ? _tracks[at.Row].Clips[at.Column] : null;

    public AudioTrack Parent(Guid clipId) => _tracks[_clips[clipId].Row];
}
