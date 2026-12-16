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

    public ClipSchedule(PreparedClip[] clips)
    {
        _clips = clips;
        _matches = new int[clips.Length];
        _order = [];
        _ends = [];
        if (clips.Length <= 8) return;
        _order = Enumerable.Range(0, clips.Length).OrderBy(i => clips[i].Clip.Start).ToArray();
        _ordered = true;
        for (var i = 0; i < clips.Length; i++)
            if (_order[i] != i) { _ordered = false; break; }
        _ends = new long[clips.Length];
        Build(0, clips.Length);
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
