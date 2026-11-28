using Reeve.Application.Abstractions;

namespace Reeve.Api.IntegrationTests;

public sealed class TestClock(DateTimeOffset utcNow) : ISystemClock
{
    private readonly DateTimeOffset _initialUtcNow = utcNow;
    public DateTimeOffset UtcNow { get; set; } = utcNow;

    public void Reset()
    {
        UtcNow = _initialUtcNow;
    }
}
