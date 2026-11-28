using StackExchange.Redis;

namespace Reeve.Infrastructure.BabyMonitor;

public static class BabyMonitorRedisKeys
{
    private const string Prefix = "reeve:babymonitor:";
    public static readonly RedisKey EvaluatorAlive = Prefix + "evaluator-alive";
    public static RedisKey Session(Guid profileId, Guid sessionId) => $"{Prefix}{{{profileId:N}}}:session:{sessionId:N}";
    public static RedisKey SessionIndex(Guid profileId) => $"{Prefix}{{{profileId:N}}}:sessions";
    public static RedisKey State(Guid profileId) => $"{Prefix}{{{profileId:N}}}:state";
    public static RedisKey Stream(Guid profileId) => $"{Prefix}{{{profileId:N}}}:stream";
}
