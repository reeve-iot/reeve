namespace Reeve.Mobile.Core.Services.Onboarding;

public static class BoundedWait
{
    public static async Task<T> AwaitAsync<T>(Task<T> task, TimeSpan timeout, TimeProvider clock, CancellationToken ct)
    {
        _ = task.ContinueWith(
            static abandoned => _ = abandoned.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadline = Task.Delay(timeout, clock, stop.Token);
        if (await Task.WhenAny(task, deadline) == task)
        {
            await stop.CancelAsync();
            return await task;
        }

        ct.ThrowIfCancellationRequested();
        throw new TimeoutException($"No answer within {timeout.TotalSeconds:0} s.");
    }

    public static Task AwaitAsync(Task task, TimeSpan timeout, TimeProvider clock, CancellationToken ct) =>
        AwaitAsync(Completed(task), timeout, clock, ct);

    private static async Task<bool> Completed(Task task)
    {
        await task;
        return true;
    }
}
