using System.Runtime.CompilerServices;

namespace Reeve.PluginHost.Tests;

internal static class Unloaded
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    public static async Task WaitAsync(WeakReference reference, string what)
    {
        using var giveUp = new CancellationTokenSource(HangGuard);
        try
        {
            await Task.Run(() => CollectUntilDead(reference, giveUp.Token));
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Gave up after {HangGuard.TotalSeconds:0} seconds collecting until {what} was collected and it was still alive.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CollectUntilDead(WeakReference reference, CancellationToken giveUp)
    {
        while (reference.IsAlive)
        {
            giveUp.ThrowIfCancellationRequested();
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }
}
