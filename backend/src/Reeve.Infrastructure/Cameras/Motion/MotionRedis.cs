using StackExchange.Redis;

namespace Reeve.Infrastructure.Cameras.Motion;

internal static class MotionRedis
{
    public static IDatabase Database(IConnectionMultiplexer redis) => redis.IsConnected
        ? redis.GetDatabase()
        : throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Redis is not connected.");
}
