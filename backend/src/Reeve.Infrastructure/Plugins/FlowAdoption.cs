using Reeve.Application.Abstractions;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Plugins;

internal static class FlowAdoption
{
    private const int MaxAttempts = 8;

    private const int MaxFaults = 2;

    public static async Task<FlowOwnerChange> ChangeOwnerAsync<TState>(
        IDatabase db,
        RedisKey key,
        ReplicaProcess? from,
        ReplicaProcess to,
        Func<string, TState?> read,
        Func<TState, ReplicaProcess?> ownerOf,
        Func<TState, ReplicaProcess?, string> withOwner)
        where TState : class
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var raw = await db.StringGetAsync(key).ConfigureAwait(false);
            var state = raw.IsNullOrEmpty ? null : read(raw!);
            if (state is null)
                return FlowOwnerChange.Gone;
            var owner = ownerOf(state);
            if (owner == to)
                return FlowOwnerChange.Changed;
            if (owner != from)
                return FlowOwnerChange.OwnedByAnother;

            var transaction = db.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(key, raw));
            var set = transaction.StringSetAsync(key, withOwner(state, to), null, true, When.Always, CommandFlags.None);
            if (await transaction.ExecuteAsync().ConfigureAwait(false))
            {
                await set.ConfigureAwait(false);
                return FlowOwnerChange.Changed;
            }
        }

        return FlowOwnerChange.OwnedByAnother;
    }

    public static async Task CreateAsync(IDatabase db, RedisKey key, string payload, TimeSpan ttl)
    {
        for (var attempt = 0; attempt <= MaxFaults; attempt++)
        {
            try
            {
                if (await db.StringSetAsync(key, payload, ttl, When.NotExists).ConfigureAwait(false))
                    return;
            }
            catch (Exception ex) when ((ex is RedisTimeoutException or RedisConnectionException) && attempt < MaxFaults)
            {
            }

            var stored = await db.StringGetAsync(key).ConfigureAwait(false);
            if ((string?)stored == payload)
                return;
            if (!stored.IsNull)
                throw new InvalidOperationException($"{key} already holds another flow.");
        }

        throw new InvalidOperationException($"{key} could not be created.");
    }

    public static async Task<FlowWriteResult> UpdateAsOwnerAsync<TState>(
        IDatabase db,
        RedisKey key,
        TState state,
        TimeSpan ttl,
        Func<string, TState?> read,
        Func<TState, ReplicaProcess?> ownerOf,
        Func<TState, ReplicaProcess?, string> withOwner,
        ReplicaProcess owner)
        where TState : class
    {
        string? unanswered = null;
        var faults = 0;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var raw = await db.StringGetAsync(key).ConfigureAwait(false);
            if (raw.IsNull)
                return new FlowWriteResult(FlowWrite.Gone);
            if (unanswered is not null && (string?)raw == unanswered)
                return new FlowWriteResult(FlowWrite.Written);
            unanswered = null;

            var stored = read(raw!);
            if (RefuseUnlessOwner(stored, ownerOf, owner) is { } refusal)
                return refusal;
            var payload = withOwner(state, owner);

            var transaction = db.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(key, raw));
            var set = transaction.StringSetAsync(key, payload, ttl);
            try
            {
                if (await transaction.ExecuteAsync().ConfigureAwait(false))
                {
                    await set.ConfigureAwait(false);
                    return new FlowWriteResult(FlowWrite.Written);
                }
            }
            catch (Exception ex) when ((ex is RedisTimeoutException or RedisConnectionException) && faults++ < MaxFaults)
            {
                unanswered = payload;
            }
        }

        throw new InvalidOperationException($"Another write to {key} landed first {MaxAttempts} times in a row.");
    }

    private static FlowWriteResult? RefuseUnlessOwner<TState>(
        TState? stored, Func<TState, ReplicaProcess?> ownerOf, ReplicaProcess owner)
        where TState : class
    {
        if (stored is null || ownerOf(stored) != owner)
            return new FlowWriteResult(FlowWrite.NotOwner, stored is null ? null : ownerOf(stored));
        return null;
    }

    public static async Task<FlowWriteResult> ClaimEndAsOwnerAsync<TState>(
        IDatabase db,
        RedisKey flowKey,
        RedisKey claimKey,
        RedisValue claimValue,
        TimeSpan claimTtl,
        Func<string, TState?> read,
        Func<TState, ReplicaProcess?> ownerOf,
        ReplicaProcess owner)
        where TState : class
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var raw = await db.StringGetAsync(flowKey).ConfigureAwait(false);
            if (raw.IsNull)
                return new FlowWriteResult(FlowWrite.Gone);
            var stored = read(raw!);
            var storedOwner = stored is null ? null : ownerOf(stored);
            if (storedOwner != owner)
                return new FlowWriteResult(FlowWrite.NotOwner, storedOwner);

            var transaction = db.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(flowKey, raw));
            var claim = transaction.StringSetAsync(claimKey, claimValue, claimTtl, When.NotExists);
            if (await transaction.ExecuteAsync().ConfigureAwait(false))
                return new FlowWriteResult(await claim.ConfigureAwait(false) ? FlowWrite.Written : FlowWrite.Taken);
        }

        throw new InvalidOperationException($"Another write to {flowKey} landed first {MaxAttempts} times in a row.");
    }

    public static async Task<FlowWriteResult> RemoveAsOwnerAsync<TState>(
        IDatabase db,
        RedisKey key,
        Func<string, TState?> read,
        Func<TState, ReplicaProcess?> ownerOf,
        ReplicaProcess owner)
        where TState : class
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var raw = await db.StringGetAsync(key).ConfigureAwait(false);
            if (raw.IsNull)
                return new FlowWriteResult(FlowWrite.Gone);
            var stored = read(raw!);
            var storedOwner = stored is null ? null : ownerOf(stored);
            if (storedOwner != owner)
                return new FlowWriteResult(FlowWrite.NotOwner, storedOwner);

            var transaction = db.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(key, raw));
            var delete = transaction.KeyDeleteAsync(key);
            if (await transaction.ExecuteAsync().ConfigureAwait(false))
            {
                await delete.ConfigureAwait(false);
                return new FlowWriteResult(FlowWrite.Written);
            }
        }

        throw new InvalidOperationException($"Another write to {key} landed first {MaxAttempts} times in a row.");
    }

}

internal readonly record struct FlowWriteResult(FlowWrite Outcome, ReplicaProcess? Stored = null);

internal enum FlowWrite
{
    Written,

    Gone,

    NotOwner,

    Taken,
}
