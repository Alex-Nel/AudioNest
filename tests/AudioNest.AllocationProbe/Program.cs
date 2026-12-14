using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Package-free control for dotnet/runtime#134724. No AudioNest, test framework,
// tracing, or formatting code runs inside the measured empty/positive windows.
var watch = Stopwatch.StartNew();
long[] empty = new long[32], positive = new long[32], pressured = new long[192];
for (var i = 0; i < empty.Length; i++) empty[i] = MeasureEmpty();
for (var i = 0; i < positive.Length; i++) positive[i] = MeasureAllocation();
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
using var ready = new ManualResetEventSlim();
Exception? workerError = null;
var requests = 0;
var initialBackgroundIndex = GC.GetGCMemoryInfo(GCKind.Background).Index;
var worker = new Thread(() =>
{
    try
    {
        // Bounded live storage: ~25 MiB including one replacement and small-object roots.
        var ring = new byte[16][];
        for (var i = 0; i < ring.Length; i++) ring[i] = new byte[1024 * 1024];
        var roots = new object[262144];
        for (var i = 0; i < roots.Length; i++) roots[i] = new Node(i);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
        ready.Set();
        for (var i = 0; i < 256 && !stop.IsCancellationRequested; i++)
        {
            ring[i % ring.Length] = new byte[1024 * 1024];
            Interlocked.Increment(ref requests);
            GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: false);
            Thread.Sleep(4);
        }
        GC.KeepAlive(roots);
        GC.KeepAlive(ring);
    }
    catch (Exception error) { workerError = error; ready.Set(); }
}) { IsBackground = true, Name = "Allocation counter control" };
worker.Start();
try
{
    if (!ready.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("GC worker startup timed out.");
    if (workerError is not null) throw new InvalidOperationException("GC worker failed.", workerError);
    for (var i = 0; i < pressured.Length; i++)
    {
        if (watch.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("Counter control timed out.");
        // Establish an allocation context outside the measured method, then only spin.
        var anchor = Allocate();
        pressured[i] = MeasureEmpty();
        GC.KeepAlive(anchor);
    }
}
finally
{
    stop.Cancel();
    if (!worker.Join(TimeSpan.FromSeconds(5))) throw new TimeoutException("GC worker shutdown timed out.");
}
if (workerError is not null) throw new InvalidOperationException("GC worker failed.", workerError);
Console.WriteLine($"runtime={RuntimeInformation.FrameworkDescription}; arch={RuntimeInformation.ProcessArchitecture}; serverGC={GCSettings.IsServerGC}; latency={GCSettings.LatencyMode}");
Console.WriteLine($"requests={requests}; backgroundGC={initialBackgroundIndex}->{GC.GetGCMemoryInfo(GCKind.Background).Index}");
Console.WriteLine($"empty: {string.Join(',', empty)}");
Console.WriteLine($"positive: {string.Join(',', positive)}");
Console.WriteLine($"pressured-empty: {string.Join(',', pressured)}");
Console.WriteLine($"emptyNonzero={empty.Count(n => n != 0)}; positive64={positive.Count(n => n == 64)}; pressuredNonzero={pressured.Count(n => n != 0)}");
// 1 retains an observed counter anomaly; 2 means the controls themselves failed.
return empty.Any(n => n != 0) || positive.Any(n => n != 64) ? 2
    : pressured.Any(n => n != 0) ? 1 : 0;

[MethodImpl(MethodImplOptions.NoInlining)]
static long MeasureEmpty()
{
    var before = GC.GetAllocatedBytesForCurrentThread();
    Thread.SpinWait(100000);
    var after = GC.GetAllocatedBytesForCurrentThread();
    return after - before;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static long MeasureAllocation()
{
    var before = GC.GetAllocatedBytesForCurrentThread();
    var value = Allocate();
    var after = GC.GetAllocatedBytesForCurrentThread();
    GC.KeepAlive(value);
    return after - before;
}

[MethodImpl(MethodImplOptions.NoInlining)]
static object Allocate() => new byte[37]; // 64 bytes including headers/alignment on these 64-bit targets.

sealed class Node(long value) { public readonly long Value = value; }
