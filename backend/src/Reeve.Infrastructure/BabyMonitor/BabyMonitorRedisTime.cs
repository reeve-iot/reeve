using StackExchange.Redis;

namespace Reeve.Infrastructure.BabyMonitor;

public interface IBabyMonitorClock { Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken); }

public sealed class BabyMonitorRedisTime(IConnectionMultiplexer redis) : IBabyMonitorClock
{
    public async Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken)
    {
        var response = await redis.GetDatabase().ExecuteAsync("TIME").WaitAsync(cancellationToken);
        RedisResult[]? parts;
        try { parts = (RedisResult[]?)response; }
        catch (InvalidCastException) { throw new RedisException("Redis TIME returned an invalid response."); }
        if (parts is null || parts.Length != 2
            || !long.TryParse((string?)parts[0], System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            || !long.TryParse((string?)parts[1], System.Globalization.CultureInfo.InvariantCulture, out var microseconds)
            || microseconds is < 0 or >= 1_000_000)
            throw new RedisException("Redis TIME returned an invalid response.");
        return DateTimeOffset.FromUnixTimeMilliseconds(checked(seconds * 1000 + microseconds / 1000));
    }
}
