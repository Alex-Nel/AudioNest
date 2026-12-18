using System.Runtime.ExceptionServices;

namespace AudioNest.Audio;

// Offline work only. Include the calling thread in the limit and leave
// headroom for playback, streaming and the UI on larger machines.
internal static class OfflineWork
{
    internal static readonly int Width = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);
    [ThreadStatic] private static bool _insideBatch;
    internal static bool CanSplit => Width > 1 && !_insideBatch;

    internal static void Run(int count, Action<int> work, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (count <= 1 || !CanSplit)
        {
            for (var i = 0; i < count; i++) work(i);
            return;
        }

        // Join all readers before releasing media. Preserve the original
        // exception type for the editor's cancellation and I/O error handling.
        var options = new ParallelOptions { MaxDegreeOfParallelism = Width, CancellationToken = token,
            TaskScheduler = TaskScheduler.Default };
        try
        {
            Parallel.For(0, count, options, i =>
            {
                // Prefer the outermost batch: do not multiply track workers
                // by stereo channels or by nested normalization scans.
                _insideBatch = true;
                try { work(i); }
                finally { _insideBatch = false; }
            });
        }
        catch (AggregateException error)
        {
            var failures = error.Flatten().InnerExceptions;
            ExceptionDispatchInfo.Throw(failures.FirstOrDefault(e => e is not OperationCanceledException) ?? failures[0]);
        }
    }
}
