using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Tests;

internal sealed class TestClock(DateTimeOffset utcNow) : ISystemClock
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;
}
