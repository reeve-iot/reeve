namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public abstract record PoolClientStep
{
    private PoolClientStep()
    {
    }

    public sealed record Create(string PoolId, string Fingerprint) : PoolClientStep;

    public sealed record Replace(string PoolId, string Fingerprint) : PoolClientStep;

    public sealed record Remove(string PoolId) : PoolClientStep;
}

public static class PoolClientPlan
{
    public static IReadOnlyList<PoolClientStep> Of(IReadOnlyDictionary<string, string> wanted, IReadOnlyDictionary<string, string> held) =>
    [
        .. held.Keys.Where(poolId => !wanted.ContainsKey(poolId)).Order(StringComparer.Ordinal).Select(poolId => new PoolClientStep.Remove(poolId)),
        .. wanted.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => StepFor(pair.Key, pair.Value, held.GetValueOrDefault(pair.Key))).OfType<PoolClientStep>(),
    ];

    private static PoolClientStep? StepFor(string poolId, string fingerprint, string? heldFingerprint) => heldFingerprint switch
    {
        null => new PoolClientStep.Create(poolId, fingerprint),
        _ when heldFingerprint == fingerprint => null,
        _ => new PoolClientStep.Replace(poolId, fingerprint),
    };
}
