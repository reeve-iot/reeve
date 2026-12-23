using Reeve.Application.Abstractions;

namespace Reeve.Api.IntegrationTests;

public sealed class TestClock(DateTimeOffset utcNow) : ISystemClock
{
    private readonly DateTimeOffset _initialUtcNow = utcNow;
    public DateTimeOffset UtcNow { get; set; } = utcNow;

    public async Task<T> RunUntilAsync<T>(Task<T> awaited)
    {
        while (!awaited.IsCompleted)
        {
            UtcNow += TimeSpan.FromMilliseconds(100);
            await Task.WhenAny(awaited, Task.Delay(50));
        }

        return await awaited;
    }

    public void Reset()
    {
        UtcNow = _initialUtcNow;
    }
}
