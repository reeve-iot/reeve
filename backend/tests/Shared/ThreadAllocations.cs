using System.Runtime.CompilerServices;

namespace Reeve.Tests.Shared;

public static class ThreadAllocations
{
    private const int Windows = 3;

    public static long During(int calls, Action call)
    {
        Pass(calls, call);
        var smallest = long.MaxValue;
        for (var window = 0; window < Windows; window++)
            smallest = Math.Min(smallest, Window(calls, call));
        return smallest;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Pass(int calls, Action call)
    {
        for (var i = 0; i < calls; i++)
            call();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static long Window(int calls, Action call)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < calls; i++)
            call();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}
