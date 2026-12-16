using AudioNest.Audio;

namespace AudioNest.Plugins;

/// <summary>Shared by sibling cache forks so playback, previews and export never host a bake concurrently.</summary>
internal sealed class PluginBakeScheduler
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool Idle => _gate.CurrentCount != 0;

    public RenderPlan Run(Func<RenderPlan> build, CancellationToken token)
    {
        _gate.Wait(token);
        try { return build(); }
        finally { _gate.Release(); }
    }

    public async Task<RenderPlan> RunAsync(Func<RenderPlan> build, CancellationToken token)
    {
        // macOS hosts native instances on the calling UI thread. Elsewhere the
        // worker must release the gate even if a synchronous UI edit is waiting.
        await _gate.WaitAsync(token).ConfigureAwait(OperatingSystem.IsMacOS());
        try
        {
            if (OperatingSystem.IsMacOS()) return build();

            var completion = new TaskCompletionSource<RenderPlan>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try { completion.SetResult(build()); }
                catch (OperationCanceledException error) { completion.SetCanceled(error.CancellationToken); }
                catch (Exception error) { completion.SetException(error); }
            })
            { IsBackground = true, Name = "AudioNest plugin bake" };

            if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return await completion.Task.ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
