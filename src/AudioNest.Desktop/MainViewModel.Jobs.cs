namespace AudioNest.Desktop;

// The active job owns busy state. Cancellation requests do not unlock editing
// until the worker has finished releasing its staged resources.
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _job;
    private bool _allowPlaybackStop;
    private JobProgress? _progress;
    private bool _refreshPending;
    private bool _refreshingPlugins;

    public void CancelOperation()
    {
        // Explicit cancellation also abandons queued registry changes, but
        // cancelling an unrelated job must not swallow a pending refresh.
        if (_refreshingPlugins) _refreshPending = false;
        _job?.Cancel();
    }

    // Only jobs independent of the live cursor may leave Pause and Stop available.
    private async Task RunAsync(Func<CancellationToken, Task> action, bool allowPlaybackStop = false)
    {
        if (_disposed || IsBusy) return;

        _preview?.Cancel();
        using var job = new CancellationTokenSource();
        _job = job;
        _allowPlaybackStop = allowPlaybackStop;
        _status = "Working… (Esc to cancel)";
        try
        {
            Notify();
            await action(job.Token);
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { _status = "Cancelled."; }
        catch (Exception error) { _status = $"Error: {error.Message}"; }
        finally
        {
            _job = null;
            _allowPlaybackStop = false;
            _progress = null;

            // Closing a window cancels the job but may precede its continuation.
            if (!_disposed)
            {
                Notify();
                if (_refreshPending) OnPluginsChanged();
            }
        }
    }

    // Tick samples the latest value. A long export must not enqueue a dispatcher
    // callback for every block rendered by the worker.
    private sealed class JobProgress(string operation) : IProgress<double>, IProgress<long>
    {
        private int _percent;
        private long _frames;
        private long _shownFrames;
        private int _shownPercent = -1;
        public string? Text { get; private set; }

        public void Report(double value) => Volatile.Write(ref _percent, (int)(value * 100));

        public void Report(long value) => Interlocked.Exchange(ref _frames, value);

        public bool Refresh()
        {
            var frames = Interlocked.Read(ref _frames);
            var percent = Volatile.Read(ref _percent);
            if (_shownFrames == frames && (frames > 0 || _shownPercent == percent)) return false;
            _shownFrames = frames;
            _shownPercent = percent;
            var amount = frames > 0 ? $"{frames:N0} frames" : $"{percent}%";
            Text = $"{operation}… {amount} (Esc to cancel)";
            return true;
        }
    }
}
