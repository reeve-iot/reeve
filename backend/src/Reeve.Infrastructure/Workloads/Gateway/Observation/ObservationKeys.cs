using StackExchange.Redis;

namespace Reeve.Infrastructure.Workloads.Gateway.Observation;

public static class ObservationKeys
{
    public const string Instances = "reeve:workload:obs:instances";
    public const string Alive = "reeve:workload:obs:alive";

    public const string ScanPattern = "reeve:workload:obs:{*";

    private const string TagPrefix = "reeve:workload:obs:{";
    private const int TagLength = 32;

    public static RedisKey Stream(Guid instanceId) => $"reeve:workload:obs:{{{instanceId:N}}}";
    public static RedisKey Cur(Guid instanceId) => $"reeve:workload:obs:{{{instanceId:N}}}:cur";
    public static RedisKey Checkpoint(Guid instanceId) => $"reeve:workload:obs:{{{instanceId:N}}}:ckpt";
    public static RedisKey Memory(Guid instanceId) => $"reeve:workload:obs:{{{instanceId:N}}}:mem";

    public static RedisKey Probe(Guid instanceId) => $"reeve:workload:obs:{{{instanceId:N}}}:probe";

    public static (Guid InstanceId, ObservationKeyKind Kind)? Parse(RedisKey key)
    {
        var text = (string?)key;
        if (text is null || !text.StartsWith(TagPrefix, StringComparison.Ordinal)
            || text.Length < TagPrefix.Length + TagLength + 1 || text[TagPrefix.Length + TagLength] != '}'
            || !Guid.TryParseExact(text.AsSpan(TagPrefix.Length, TagLength), "N", out var instanceId))
            return null;
        ObservationKeyKind? kind = text[(TagPrefix.Length + TagLength + 1)..] switch
        {
            "" => ObservationKeyKind.Stream,
            ":cur" => ObservationKeyKind.Cursor,
            ":ckpt" => ObservationKeyKind.Checkpoint,
            ":mem" => ObservationKeyKind.Memory,
            ":probe" => ObservationKeyKind.Probe,
            _ => null,
        };
        return kind is { } k ? (instanceId, k) : null;
    }

    public static RedisKey[] All(Guid instanceId) =>
        [Stream(instanceId), Cur(instanceId), Checkpoint(instanceId), Memory(instanceId), Probe(instanceId)];
}

public enum ObservationKeyKind { Stream, Cursor, Checkpoint, Memory, Probe }
