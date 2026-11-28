namespace Reeve.Infrastructure.Tests.Plugins;

internal static class Spin
{
    private const int HotHops = 100;
    private static readonly TimeSpan HangBound = TimeSpan.FromSeconds(10);

    public static async Task UntilAsync(Func<bool> condition, TimeSpan? within = null, string? because = null)
    {
        var deadline = DateTime.UtcNow + (within ?? HangBound);
        for (var hops = 0; !condition(); hops++)
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException(because is null ? "The awaited state was not reached." : $"The awaited state was not reached: {because}");

            if (hops < HotHops)
                await Task.Yield();
            else
                await Park();
        }
    }

    public static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan? within = null, string? because = null)
    {
        var deadline = DateTime.UtcNow + (within ?? HangBound);
        for (var hops = 0; !await condition(); hops++)
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException(because is null ? "The awaited state was not reached." : $"The awaited state was not reached: {because}");

            if (hops < HotHops)
                await Task.Yield();
            else
                await Park();
        }
    }

    private static async Task Park() => await Task.Delay(TimeSpan.FromMilliseconds(2));
}
