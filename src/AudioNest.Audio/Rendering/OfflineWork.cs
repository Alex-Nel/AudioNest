using System.Runtime.ExceptionServices;

namespace AudioNest.Audio;

// Offline work only. Include the calling thread in the limit and leave
// headroom for playback, streaming and the UI on larger machines.
internal static class OfflineWork
{
    internal static readonly int Width = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);

    internal static void Run(int count, Action<int> work, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (count <= 1 || Width == 1)
        {
            for (var i = 0; i < count; i++) work(i);
            return;
        }

        // Join all readers before releasing media. Preserve the original
        // exception type for the editor's cancellation and I/O error handling.
        var options = new ParallelOptions { MaxDegreeOfParallelism = Width, CancellationToken = token,
            TaskScheduler = TaskScheduler.Default };
        try { Parallel.For(0, count, options, work); }
        catch (AggregateException error)
        {
            var failures = error.Flatten().InnerExceptions;
            ExceptionDispatchInfo.Throw(failures.FirstOrDefault(e => e is not OperationCanceledException) ?? failures[0]);
        }
    }
}
