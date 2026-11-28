using System.Runtime.CompilerServices;

namespace Reeve.Tests.Shared;

public static class ThreadAllocations
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static long During(int calls, Action call)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < calls; i++)
            call();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}
