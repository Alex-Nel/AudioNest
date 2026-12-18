using AudioNest.Audio;
using AudioNest.Plugins;
using Xunit;

namespace AudioNest.Tests;

public sealed partial class PluginTests
{
    [Fact]
    public void ParallelChoicesAreLocalAndDoNotInvalidateCachedAudio()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "gain.vst3");
        File.WriteAllText(path, "fixture");
        var registry = new PluginRegistry(temp.Path);
        registry.Merge([Registration(path)]);
        var entry = Assert.Single(registry.Entries);
        Assert.Equal(PluginParallelMode.Automatic, entry.ParallelMode);
        Assert.False(entry.AllowsParallel);
        Assert.False(entry.Verified);
        var changes = 0;
        var revision = registry.Revision;
        registry.Changed += () => changes++;
        registry.SetParallelMode(entry, PluginParallelMode.Enabled);
        registry.SetParallelEnabled(false);
        Assert.Equal(0, changes);
        Assert.Equal(revision, registry.Revision);
        registry = new PluginRegistry(temp.Path);
        Assert.False(registry.ParallelEnabled);
        registry.Merge([Registration(path)]);
        Assert.True(Assert.Single(registry.Entries).AllowsParallel);
        registry.SetParallelMode(registry.Entries[0], PluginParallelMode.Disabled);
        registry.SetParallelEnabled(true);
        registry = new PluginRegistry(temp.Path);
        Assert.True(registry.ParallelEnabled);
        Assert.False(Assert.Single(registry.Entries).AllowsParallel);
        Assert.Single(registry.EnabledEffects);

        var verified = entry with { VerifiedBinary = entry.BinaryStamp() };
        Assert.True(verified.AllowsParallel);
        File.AppendAllText(path, " update");
        Assert.False(verified.AllowsParallel);
        registry.SetParallelMode(registry.Entries[0], PluginParallelMode.Enabled);
        var relocated = Path.Combine(temp.Path, "another.vst3");
        File.Copy(path, relocated);
        registry.Merge([Registration(relocated)]);
        Assert.False(Assert.Single(registry.Entries).AllowsParallel);
    }

    [Fact]
    public void NativeWorkersAreBoundedAndJoinedAfterCancellationOrFailure()
    {
        if (!PluginRegistry.ParallelSupported) return;
        var batch = new NativeBakeBatch(new Dictionary<string, PluginRegistration>());
        var width = OfflineWork.Width;
        using var ready = new Barrier(width);
        var threads = new Thread[width];
        using var cancel = new CancellationTokenSource();
        Assert.Throws<IOException>(() => batch.Run(20, i =>
        {
            threads[i] = Thread.CurrentThread;
            if (!ready.SignalAndWait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            if (i == 0)
            {
                cancel.Cancel();
                throw new IOException();
            }
            cancel.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            cancel.Token.ThrowIfCancellationRequested();
        }, cancel.Token));
        Assert.Equal(width, threads.Distinct().Count());
        Assert.All(threads, thread => Assert.False(thread.IsAlive));
        Assert.ThrowsAny<OperationCanceledException>(() => batch.Run(4, _ => Assert.Fail(), cancel.Token));

        var complete = 0;
        batch.Run(9, _ =>
        {
            Assert.False(OfflineWork.CanSplit);
            Assert.False(Thread.CurrentThread.IsThreadPoolThread);
            if (OperatingSystem.IsWindows()) Assert.Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
            Interlocked.Increment(ref complete);
        }, default);
        Assert.Equal(9, complete);
    }
}
