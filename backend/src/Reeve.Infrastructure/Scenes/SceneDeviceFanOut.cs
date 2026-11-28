using System.Runtime.ExceptionServices;

namespace Reeve.Infrastructure.Scenes;

internal static class SceneDeviceFanOut
{
    internal static async Task<TOutcome[]> RunAsync<TItem, TOutcome>(
        IReadOnlyList<TItem> items,
        int maxParallel,
        Func<TItem, CancellationToken, Task<TOutcome>> branch,
        CancellationToken cancellationToken)
    {
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var slots = new SemaphoreSlim(maxParallel);
        ExceptionDispatchInfo? first = null;

        void Fail(Exception ex)
        {
            Interlocked.CompareExchange(ref first, ExceptionDispatchInfo.Capture(ex), null);
            abort.Cancel();
        }

        async Task<TOutcome?> RunOne(TItem item)
        {
            try
            {
                await slots.WaitAsync(abort.Token);
            }
            catch (Exception ex)
            {
                Fail(ex);
                return default;
            }

            try
            {
                abort.Token.ThrowIfCancellationRequested();
                return await branch(item, abort.Token);
            }
            catch (Exception ex)
            {
                Fail(ex);
                return default;
            }
            finally
            {
                slots.Release();
            }
        }

        var all = await Task.WhenAll(items.Select(RunOne));
        first?.Throw();
        return all!;
    }
}
