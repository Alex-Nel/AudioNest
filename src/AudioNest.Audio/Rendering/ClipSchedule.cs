namespace AudioNest.Audio;

// A balanced interval tree in start order. Each schedule has one consumer:
// mixer, callback reservations, and read-ahead use independent scratch.
internal sealed class ClipSchedule
{
    private readonly PreparedClip[] _clips;
    private readonly int[] _order;
    private readonly long[] _ends;
    private readonly int[] _matches;
    private readonly bool _ordered;
    public int Length => _clips.Length;
    public PreparedClip this[int index] => _clips[index];
    public PreparedClip Match(int position) => _clips[_matches[position]];

    // Only for an unchanged set of immutable voices.
    internal ClipSchedule Fork() => new(_clips, this);

    public ClipSchedule(PreparedClip[] clips, ClipSchedule? previous = null)
    {
        _clips = clips;
        _matches = new int[clips.Length];
        _order = [];
        _ends = [];
        if (clips.Length <= 8) return;

        // The tree stores positions and time bounds only. Always keep the
        // query scratch private, including during background preparation.
        if (previous is not null && previous.TryMatchOrder(clips, out var moved, out var resized))
        {
            if (moved < 0 && !resized)
            {
                _order = previous._order;
                _ordered = previous._ordered;
                _ends = previous._ends;
                return;
            }
            _order = moved < 0 ? previous._order : Reposition(previous._order, moved);
        }
        else
            _order = Enumerable.Range(0, clips.Length).OrderBy(i => clips[i].Clip.Start).ToArray();

        _ordered = true;
        for (var i = 0; i < clips.Length; i++)
            if (_order[i] != i) { _ordered = false; break; }
        _ends = new long[clips.Length];
        Build(0, clips.Length);
    }

    // A single moved start can be reinserted in linear time. A trim that
    // changes only end bounds needs no sorting at all.
    private bool TryMatchOrder(PreparedClip[] clips, out int moved, out bool resized)
    {
        moved = -1;
        resized = false;
        if (ReferenceEquals(_clips, clips)) return true;
        if (clips.Length != _clips.Length) return false;
        for (var i = 0; i < clips.Length; i++)
        {
            var a = _clips[i].Clip;
            var b = clips[i].Clip;
            if (ReferenceEquals(a, b)) continue;
            resized |= a.Length != b.Length;
            if (a.Start == b.Start) continue;
            if (moved >= 0) return false;
            moved = i;
        }
        return true;
    }

    private int[] Reposition(int[] previous, int moved)
    {
        // Match OrderBy's stable order for equal starts. Only modify a copy;
        // playback can still be walking the original tree.
        var order = (int[])previous.Clone();
        var at = Array.IndexOf(order, moved);
        var start = _clips[moved].Clip.Start;
        int Compare(int index)
        {
            var other = _clips[index].Clip.Start;
            return other == start ? index.CompareTo(moved) : other.CompareTo(start);
        }

        while (at > 0 && Compare(order[at - 1]) > 0)
        {
            order[at] = order[at - 1];
            at--;
        }
        while (at + 1 < order.Length && Compare(order[at + 1]) < 0)
        {
            order[at] = order[at + 1];
            at++;
        }
        order[at] = moved;
        return order;
    }

    private long Build(int lo, int hi)
    {
        if (lo == hi) return 0;
        var mid = lo + (hi - lo) / 2;
        return _ends[mid] = Math.Max(_clips[_order[mid]].Clip.End,
            Math.Max(Build(lo, mid), Build(mid + 1, hi)));
    }

    // Valid until the next query. Keep original summation and reservation order
    // even when clips have been moved out of chronological order.
    public ReadOnlySpan<int> Overlapping(long from, long to)
    {
        var count = 0;
        if (_order.Length != 0)
        {
            Collect(0, Length, from, to, ref count);
            if (_ordered || count <= 1) return _matches.AsSpan(0, count);
            if (count <= 16 || count <= Length / 8)
            {
                _matches.AsSpan(0, count).Sort();
                return _matches.AsSpan(0, count);
            }
        }
        // Dense, shuffled overlaps are cheaper to gather in order than to sort.
        count = 0;
        for (var i = 0; i < _clips.Length; i++)
            if (_clips[i].Clip.Start < to && _clips[i].Clip.End > from) _matches[count++] = i;
        return _matches.AsSpan(0, count);
    }

    private void Collect(int lo, int hi, long from, long to, ref int count)
    {
        if (lo == hi) return;
        var mid = lo + (hi - lo) / 2;
        if (_ends[mid] <= from || _clips[_order[lo]].Clip.Start >= to) return;
        Collect(lo, mid, from, to, ref count);
        var index = _order[mid];
        var clip = _clips[index].Clip;
        if (clip.Start >= to) return;
        if (clip.End > from) _matches[count++] = index;
        Collect(mid + 1, hi, from, to, ref count);
    }
}
