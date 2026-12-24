namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal static class Waits
{
    public static readonly TimeSpan Deferred = TimeSpan.FromSeconds(60);

    public static Task UntilAsync(Func<bool> condition, string because, TimeSpan? bound = null) =>
        UntilAsync(() => Task.FromResult(condition()), because, bound);

    public static async Task UntilAsync(Func<Task<bool>> condition, string because, TimeSpan? bound = null)
    {
        var limit = bound ?? Deferred;
        using var cancellation = new CancellationTokenSource(limit);
        while (!await condition())
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellation.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Not within {limit.TotalSeconds:0} s: {because}.");
            }
        }
    }
}
