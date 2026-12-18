using System.Collections.Immutable;
using AudioNest.Domain;

namespace AudioNest.Desktop;

public sealed partial class TimelineControl
{
    private readonly Dictionary<Guid, ClipIndex> _indexes = [];
    private AudioProject? _indexedProject;

    // Keep indexes only for the displayed snapshot. Both rendering and hover
    // queries run on the UI thread and consume their results immediately.
    private ReadOnlySpan<AudioClip> Candidates(AudioTrack track, double left, double right)
    {
        if (track.Clips.Length < 64) return track.Clips.AsSpan();
        if (!_indexes.TryGetValue(track.Id, out var index))
            _indexes[track.Id] = index = new ClipIndex(track.Clips);

        // Allow for the two-pixel minimum clip width, three-pixel resize
        // halo and rounding. The original pixel tests decide exact hits.
        return index.Query(Frame(left - 6), Frame(right + 6));
    }

    private sealed class ClipIndex
    {
        private readonly ImmutableArray<AudioClip> _clips;
        private readonly int[] _order;
        private readonly long[] _ends;
        private readonly int[] _matches;
        private readonly AudioClip[] _visible;

        public ClipIndex(ImmutableArray<AudioClip> clips)
        {
            _clips = clips;
            _order = Enumerable.Range(0, clips.Length).OrderBy(i => clips[i].Start).ToArray();
            _ends = new long[clips.Length];
            _matches = new int[clips.Length];
            _visible = new AudioClip[clips.Length];
            Build(0, clips.Length);
        }

        private long Build(int lo, int hi)
        {
            if (lo == hi) return 0;
            var mid = lo + (hi - lo) / 2;
            return _ends[mid] = Math.Max(_clips[_order[mid]].End, Math.Max(Build(lo, mid), Build(mid + 1, hi)));
        }

        public ReadOnlySpan<AudioClip> Query(long from, long to)
        {
            var count = 0;
            Collect(0, _order.Length, from, to, ref count);
            // Preserve original paint order, including ties and overlapping clips.
            if (count > _order.Length / 2) return _clips.AsSpan();
            _matches.AsSpan(0, count).Sort();
            for (var i = 0; i < count; i++) _visible[i] = _clips[_matches[i]];
            return _visible.AsSpan(0, count);
        }

        private void Collect(int lo, int hi, long from, long to, ref int count)
        {
            if (lo == hi) return;
            var mid = lo + (hi - lo) / 2;
            if (_ends[mid] < from || _clips[_order[lo]].Start > to) return;
            Collect(lo, mid, from, to, ref count);
            var clip = _clips[_order[mid]];
            if (clip.Start > to) return;
            if (clip.End >= from) _matches[count++] = _order[mid];
            Collect(mid + 1, hi, from, to, ref count);
        }
    }
}
