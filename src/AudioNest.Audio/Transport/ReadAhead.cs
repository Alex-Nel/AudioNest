namespace AudioNest.Audio;

internal readonly record struct PageKey(IAudioSource Source, long Number);

// One callback-owned pointer per plan, independent of the number of voices.
internal sealed class PageBinding
{
    public Dictionary<PageKey, float[]>? Pages;

    // The protected window belongs to the executing plan, never the voice.
    // An older callback may still be reading the same clip during an edit.
    public bool TryReserve(IRealtimeAudioReader reader, long start, int frames) =>
        reader is PageReader paged ? paged.TryReserve(this, start, frames) : reader.TryReserve(start, frames);

    public bool TryRead(IRealtimeAudioReader reader, long start, Span<float> destination) =>
        reader is PageReader paged ? paged.TryRead(this, start, destination) : reader.TryRead(start, destination);
}

// Immutable source address. Without a protected callback window, no pages
// are safe to read or reserve through the standalone reader interface.
internal sealed class PageReader(IAudioSource source) : IRealtimeAudioReader
{
    internal const int Frames = 8192;
    bool IRealtimeAudioReader.TryReserve(long startFrame, int frames) => false;
    bool IRealtimeAudioReader.TryRead(long startFrame, Span<float> destination) => false;

    internal bool TryReserve(PageBinding binding, long startFrame, int frames)
    {
        if (binding.Pages is not { } pages) return false;
        var last = (startFrame + frames - 1) / Frames;
        for (var page = startFrame / Frames; page <= last; page++)
            if (!pages.ContainsKey(new(source, page))) return false;
        return true;
    }

    public void Release(long startFrame, int frames) { } // Protected until the entire callback returns.

    internal bool TryRead(PageBinding binding, long startFrame, Span<float> destination)
    {
        if (binding.Pages is not { } pages) return false;
        while (!destination.IsEmpty)
        {
            if (!pages.TryGetValue(new(source, startFrame / Frames), out var page)) return false;
            var offset = (int)(startFrame % Frames) * 2;
            var count = Math.Min(destination.Length, page.Length - offset);
            page.AsSpan(offset, count).CopyTo(destination);
            startFrame += count / 2;
            destination = destination[count..];
        }
        return true;
    }
}

/// <summary>One producer per playing transport. Up to three 32 MiB windows:
/// building, published and in-flight. Unchanged pages are shared across windows.</summary>
internal sealed class ReadAhead : IDisposable
{
    private const int MaxPages = 512;
    private sealed record Window(RenderPlan Plan, long Start, long End, Dictionary<PageKey, float[]> Pages);
    private readonly Func<RenderPlan?> _plan;
    private readonly Func<long> _position;
    private volatile bool _stopped;
    private int _missed;
    private readonly BufferTarget _target = new();
    internal Task Completion { get; }
    internal bool Stopped => _stopped;
    private readonly List<float[]> _pool = [];
    private readonly HashSet<PageKey> _requested = [];
    private readonly List<PageKey> _ordered = [];
    private readonly HashSet<float[]> _protectedPages = [];
    private Window? _ready;
    private Window? _reading;
    private int _minimum = PageReader.Frames;
    private readonly PlaybackMetrics _metrics;

    private sealed class Request
    {
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile Exception? Error;
    }

    private Request _request = new();
    public Exception? Error => Volatile.Read(ref _request).Error;
    public Task Primed => Volatile.Read(ref _request).Ready.Task;

    // Device stopped, new position already installed. The one producer can
    // finish a pending OS read without making the UI wait for it on every seek.
    public void Reprime() => Interlocked.Exchange(ref _request, new()).Ready.TrySetResult();

    internal long Buffered(long position) => Volatile.Read(ref _ready) is { } window && position >= window.Start
        ? Math.Max(0, window.End - position) : 0;

    public ReadAhead(Func<RenderPlan?> plan, Func<long> position, Task previous, PlaybackMetrics metrics)
    {
        _metrics = metrics;
        _plan = plan;
        _position = position;
        Completion = StartAsync(previous);
    }

    // Serialize generations without joining a blocked OS read on the control
    // thread. Superseded starts never allocate pages or spawn another worker.
    private async Task StartAsync(Task previous)
    {
        await previous.ConfigureAwait(false);
        if (!_stopped)
            await Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning,
                TaskScheduler.Default).ConfigureAwait(false);
    }

    public void Miss() => Volatile.Write(ref _missed, 1);

    public void Finish() => _stopped = true;

    // Single callback consumer: publish a hazard pointer, then revalidate.
    // Never retry in the callback. A concurrent publication can defer one block.
    public RenderPlan? Enter(long position, int frames)
    {
        if (frames > Volatile.Read(ref _minimum)) Volatile.Write(ref _minimum, frames);
        var window = Volatile.Read(ref _ready);
        if (window is null) return null;
        Interlocked.Exchange(ref _reading, window);
        if (!ReferenceEquals(window, Volatile.Read(ref _ready)) ||
            position < window.Start || position >= window.End ||
            window.End - position < Math.Min(frames, window.Plan.Duration - position))
        {
            Exit();
            return null;
        }
        window.Plan.Binding.Pages = window.Pages;
        return window.Plan;
    }

    public void Exit()
    {
        if (_reading is { } window) window.Plan.Binding.Pages = null;
        Volatile.Write(ref _reading, null);
    }

    private void Run()
    {
        try { Pump(); }
        finally
        {
            Interlocked.Exchange(ref _ready, null);
            _pool.Clear();
            _metrics.SetPoolBytes(0);
            _requested.Clear();
            _ordered.Clear();
            _protectedPages.Clear();
        }
    }

    private void Pump()
    {
        while (!_stopped)
        {
            var request = Volatile.Read(ref _request);
            if (request.Error is not null) { Thread.Sleep(8); continue; }
            var plan = _plan();
            if (plan is null || plan.DiskVoices.Length == 0 || _position() >= plan.Duration)
            {
                if (_ready is not null) Interlocked.Exchange(ref _ready, null);
                request.Ready.TrySetResult();
                Thread.Sleep(8);
                continue;
            }
            try
            {
                var start = _position();
                var current = _ready;
                var minimum = Volatile.Read(ref _minimum);
                if (current?.Plan == plan && start >= current.Start &&
                    (current.End == plan.Duration || current.End - start >= Math.Max(minimum, (current.End - current.Start) / 2)))
                {
                    request.Ready.TrySetResult();
                    Thread.Sleep(3);
                    continue;
                }
                var began = System.Diagnostics.Stopwatch.GetTimestamp();
                Window? next;
                foreach (var queue in plan.PlaybackQueues) queue.BeginFill();
                try { next = Fill(plan, start, minimum, current, request); }
                finally { foreach (var queue in plan.PlaybackQueues) queue.EndFill(); }
                if (!_stopped && next is not null && plan == _plan() && request == Volatile.Read(ref _request))
                {
                    _target.Observe(System.Diagnostics.Stopwatch.GetElapsedTime(began), Interlocked.Exchange(ref _missed, 0) != 0);
                    Interlocked.Exchange(ref _ready, next);
                    request.Ready.TrySetResult();
                }
            }
            catch (Exception error)
            {
                if (plan != _plan() || _stopped) continue;
                request.Error = error;
                request.Ready.TrySetResult();
            }
        }
    }

    // Plan the window before doing I/O. A partially covered slice cannot be
    // published: every active voice must be available for a callback to advance.
    private long CollectPages(RenderPlan plan, long start, int minimum)
    {
        var requested = _requested;
        var ordered = _ordered;
        requested.Clear();
        ordered.Clear();
        var end = start;
        var goal = start + Math.Min(plan.Duration - start, Math.Max(_target.Frames(plan.Format.SampleRate), minimum));

        // Breadth first: cover every voice for the nearest slice before extending.
        while (end < goal)
        {
            var next = end + Math.Min(goal - end, end == start ? minimum : PageReader.Frames);
            var previous = ordered.Count;
            foreach (var match in plan.DiskVoices.Overlapping(end, next))
            {
                var voice = plan.DiskVoices[match];
                var clip = voice.Clip;
                var from = Math.Max(end, clip.Start);
                var to = Math.Min(next, clip.End);
                if (to <= from) continue;
                var source = voice.Source;
                var last = (clip.SourceOffset + (to - clip.Start) - 1) / PageReader.Frames;
                for (var p = (clip.SourceOffset + (from - clip.Start)) / PageReader.Frames; p <= last; p++)
                {
                    var key = new PageKey(source, p);
                    if (requested.Add(key)) ordered.Add(key);
                    if (ordered.Count > MaxPages) break;
                }
                if (ordered.Count > MaxPages) break;
            }
            if (ordered.Count > MaxPages)
            {
                if (previous == 0) throw new InvalidOperationException("Too many simultaneous disk sources. Mute or mix down tracks.");
                ordered.RemoveRange(previous, ordered.Count - previous);
                break;
            }
            end = next;
        }

        return end;
    }

    private Window? Fill(RenderPlan plan, long start, int minimum, Window? current, Request request)
    {
        using var media = plan.RetainMedia();
        var end = CollectPages(plan, start, minimum);

        // No reader can newly acquire an older window after the ready exchange.
        // The current window and the one already held are the only possible readers.
        var protectedPages = _protectedPages;
        protectedPages.Clear();
        if (current is not null) protectedPages.UnionWith(current.Pages.Values);
        if (Volatile.Read(ref _reading) is { } pinned) protectedPages.UnionWith(pinned.Pages.Values);

        var pages = new Dictionary<PageKey, float[]>(_ordered.Count);
        var index = 0;
        foreach (var key in _ordered)
        {
            if (_stopped || _plan() != plan || request != Volatile.Read(ref _request)) return null;
            if (current is not null && current.Pages.TryGetValue(key, out var reused))
            {
                pages.Add(key, reused);
                continue;
            }
            while (index < _pool.Count && protectedPages.Contains(_pool[index])) index++;
            if (index == _pool.Count)
            {
                _pool.Add(new float[PageReader.Frames * 2]);
                _metrics.SetPoolBytes((long)_pool.Count * PageReader.Frames * ProjectPcm.BytesPerFrame);
            }
            var buffer = _pool[index++];
            var frame = key.Number * PageReader.Frames;
            var frames = (int)Math.Min(PageReader.Frames, key.Source.FrameCount - frame);
            var destination = buffer.AsSpan(0, frames * 2);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            if (key.Source is DiskPcm disk) disk.ReadPage(frame, destination);
            else key.Source.Offline.Read(frame, destination);
            _metrics.PageRead(started, destination.Length * sizeof(float));
            pages.Add(key, buffer);
        }
        return new(plan, start, end, pages);
    }

    public void Dispose()
    {
        Finish();
        _request.Ready.TrySetResult();
    }
}
