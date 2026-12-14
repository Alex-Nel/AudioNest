using System.Runtime.CompilerServices;
using Xunit;

namespace AudioNest.Tests;

[Trait("Category", "AudioAllocation")]
public sealed class AllocationMeasurementTests
{
    [Fact]
    public void CounterStillDetectsActualManagedAllocations()
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        var value = Allocate();
        var after = GC.GetAllocatedBytesForCurrentThread();
        GC.KeepAlive(value);
        Assert.True(after - before >= 37, "The isolated allocation testhost must still count real allocations.");
        Assert.Throws<Xunit.Sdk.EqualException>(() => Assert.Equal(before, after));
    }

    // A non-inlined factory keeps the positive control on the managed heap.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static object Allocate() => new byte[37];
}
