using System.Diagnostics;
using AudioNest.Domain;
using Avalonia.Threading;

namespace AudioNest.Desktop;

// The active job owns busy state. Cancellation requests do not unlock editing
// until the worker has finished releasing its staged resources.
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _job;
    private bool _allowPlaybackStop;
    private JobProgress? _progress;
    private AudioProject? _pendingProject;
    private long _jobStarted;
    private bool _refreshPending;
    private bool _refreshingPlugins;

    public bool ShowJobProgress { get; private set; }
    public bool IsJobIndeterminate => ShowJobProgress && _progress?.Percent is null;
    public int JobPercent => _progress?.Percent ?? 0;

    public void CancelOperation()
    {
        // Explicit cancellation also abandons queued registry changes, but
        // cancelling an unrelated job must not swallow a pending refresh.
        if (_refreshingPlugins) _refreshPending = false;
        if (_job is not { } job) return;
        job.Cancel();
        NotifyStatus();
    }

    // Only jobs independent of the live cursor may leave Pause and Stop available.
    private async Task RunAsync(string operation, Func<CancellationToken, Task> action,
        bool allowPlaybackStop = false, AudioProject? pending = null)
    {
        if (_disposed || IsBusy) return;

        _preview?.Cancel();
        using var job = new CancellationTokenSource();
        _job = job;
        _allowPlaybackStop = allowPlaybackStop;
        _jobStarted = Stopwatch.GetTimestamp();
        _status = $"{operation}… (Esc to cancel)";
        try
        {
            // Only the view sees this snapshot. Playback, persistence and history still
            // use the session's committed project until preparation succeeds.
            if (pending is not null)
            {
                _pendingProject = pending;
                _timeline.Update(pending.Tracks);
                SyncTrackHeaders();
            }
            Notify();
            // macOS native plugin hosting can occupy the UI thread during preparation.
            // Let the pending layout render first without moving plugins off that thread.
            if (pending is not null && OperatingSystem.IsMacOS() && Dispatcher.UIThread.CheckAccess())
                await Dispatcher.Yield(DispatcherPriority.Background);
            await action(job.Token);
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { _status = "Cancelled."; }
        catch (Exception error) { _status = $"Error: {error.Message}"; }
        finally
        {
            // A successful session publication already cleared the pending snapshot.
            if (_pendingProject is not null)
            {
                _pendingProject = null;
                _timeline.Update(Project.Tracks);
                if (!_disposed) SyncTrackHeaders();
            }
            _job = null;
            ShowJobProgress = false;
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

    // Use the existing UI clock so fast operations never flash an animated bar.
    private void RefreshJobProgress()
    {
        if (!IsBusy) return;
        var updated = _progress?.Refresh() == true;
        if (updated) NotifyStatus();
        if (!ShowJobProgress)
        {
            if (Stopwatch.GetElapsedTime(_jobStarted).TotalMilliseconds < 180) return;
            ShowJobProgress = true;
            PropertyChanged?.Invoke(this, new(nameof(ShowJobProgress)));
        }
        else if (!updated) return;

        PropertyChanged?.Invoke(this, new(nameof(IsJobIndeterminate)));
        PropertyChanged?.Invoke(this, new(nameof(JobPercent)));
    }

    // Tick samples the latest value. A long export must not enqueue a dispatcher
    // callback for every block rendered by the worker.
    private sealed class JobProgress(string operation) : IProgress<double>, IProgress<long>
    {
        private int _percent = -1;
        private long _frames;
        private long _shownFrames;
        private int _shownPercent = -1;
        public int? Percent => _shownFrames == 0 && _shownPercent >= 0 ? _shownPercent : null;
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
