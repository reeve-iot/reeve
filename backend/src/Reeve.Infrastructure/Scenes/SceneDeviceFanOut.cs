namespace Reeve.Infrastructure.Scenes;

internal static class SceneDeviceFanOut
{
    internal static async Task<TOutcome[]> RunAsync<TItem, TOutcome>(
        IReadOnlyList<TItem> items,
        int maxParallel,
        Func<TItem, CancellationToken, Task<TOutcome>> branch,
        CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(maxParallel);

        async Task<TOutcome> RunOne(TItem item)
        {
            await slots.WaitAsync(cancellationToken);
            try
            {
                return await branch(item, cancellationToken);
            }
            finally
            {
                slots.Release();
            }
        }

        return await Task.WhenAll(items.Select(RunOne));
    }
}
