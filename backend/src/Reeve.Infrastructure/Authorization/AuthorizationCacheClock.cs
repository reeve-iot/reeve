namespace Reeve.Infrastructure.Authorization;

public sealed class AuthorizationCacheClock(TimeProvider provider)
{
    public long GetTimestamp() => provider.GetTimestamp();

    public TimeSpan GetElapsedTime(long startingTimestamp) => provider.GetElapsedTime(startingTimestamp);
}
