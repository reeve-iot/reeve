using Reeve.Application.Abstractions;

namespace Reeve.Infrastructure.Authentication;

public sealed class SystemClock : ISystemClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
