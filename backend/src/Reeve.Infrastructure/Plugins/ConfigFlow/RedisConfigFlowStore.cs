using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Common;
using Reeve.Application.Plugins.ConfigFlow;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Plugins.ConfigFlow;

public sealed class RedisConfigFlowStore(
    IConnectionMultiplexer redis,
    IOptions<ConfigFlowOptions> options,
    ISystemClock clock,
    ILogger<RedisConfigFlowStore> logger) : IConfigFlowStore
{
    private const int MaxSlotFaults = 2;

    private readonly IDatabase db = redis.GetDatabase();
    private readonly ConfigFlowOptions opts = options.Value;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private TimeSpan SlotTtl => TimeSpan.FromSeconds(opts.TtlSeconds * 3);

    private TimeSpan StaleSlotAge => TimeSpan.FromSeconds(Math.Max(120, opts.ReconciliationIntervalSeconds * 2));

    internal static string FlowKey(string flowId) => $"configflow:{flowId}";
    internal static string UserSlotsKey(Guid userId) => $"configflow:user:{userId:N}:slots";
    internal static string UserFlowSetKey(Guid userId) => $"configflow:user:{userId:N}:flows";

    internal const string DeadlinesKey = "configflow:deadlines";

    public async Task<ConfigFlowState?> GetAsync(string flowId, CancellationToken ct)
    {
        var json = await db.StringGetAsync(FlowKey(flowId));
        return json.IsNullOrEmpty ? null : Read(json!, flowId);
    }

    public async Task CreateAsync(ConfigFlowState state, CancellationToken ct)
    {
        var ttl = TimeSpan.FromSeconds(opts.TtlSeconds);
        await FlowAdoption.CreateAsync(db, FlowKey(state.FlowId), JsonSerializer.Serialize(state, JsonOpts), opts.StateLifetime(ttl));
        await TrackAsync(state, ttl);
    }

    public async Task SaveStepAsync(ConfigFlowState state, ReplicaProcess owner, CancellationToken ct)
    {
        var ttl = TimeSpan.FromSeconds(opts.TtlSeconds);
        var write = await FlowAdoption.UpdateAsOwnerAsync(
            db, FlowKey(state.FlowId), state, opts.StateLifetime(ttl), raw => Read(raw, state.FlowId), s => s.Owner, WithOwner, owner);
        switch (write.Outcome)
        {
            case FlowWrite.Gone:
                throw new ConfigFlowNotFoundException(state.FlowId);
            case FlowWrite.NotOwner:
                throw Refused(state.FlowId, "step write", write.Stored, owner);
        }

        await TrackAsync(state, ttl);
    }

    public async Task<bool> ClaimEndAsOwnerAsync(
        string flowId, ReplicaProcess owner, string endClaimKey, string endClaimValue, TimeSpan endClaimTtl, CancellationToken ct)
    {
        var claim = await FlowAdoption.ClaimEndAsOwnerAsync(
            db, FlowKey(flowId), endClaimKey, endClaimValue, endClaimTtl, raw => Read(raw, flowId), s => s.Owner, owner);
        return claim.Outcome switch
        {
            FlowWrite.Written => true,
            FlowWrite.NotOwner => throw Refused(flowId, "step end", claim.Stored, owner),
            _ => false,
        };
    }

    private FlowOwnerLostException Refused(string flowId, string write, ReplicaProcess? stored, ReplicaProcess owner)
    {
        logger.LogWarning("Config flow {FlowId}: a {Write} was refused. The recorded owner is {StoredOwner}; this process is {Owner}.",
            LogValue.Safe(flowId), write, stored, owner);
        return new FlowOwnerLostException(flowId);
    }

    private async Task TrackAsync(ConfigFlowState state, TimeSpan ttl)
    {
        var userSetKey = UserFlowSetKey(state.UserId);

        var batch = db.CreateBatch();
        var saddTask = batch.SetAddAsync(userSetKey, state.FlowId);
        var setTtl = ttl * 2;
        var setExpireIfAbsentTask = batch.KeyExpireAsync(userSetKey, setTtl, ExpireWhen.HasNoExpiry);
        var extendExpireTask = batch.KeyExpireAsync(userSetKey, setTtl, ExpireWhen.GreaterThanCurrentExpiry);
        var keepSlotTask = batch.KeyExpireAsync(UserSlotsKey(state.UserId), setTtl, ExpireWhen.GreaterThanCurrentExpiry);
        var deadlineTask = batch.SortedSetAddAsync(DeadlinesKey, state.FlowId, (clock.UtcNow + ttl).ToUnixTimeMilliseconds());
        batch.Execute();
        await Task.WhenAll(saddTask, setExpireIfAbsentTask, extendExpireTask, keepSlotTask, deadlineTask);
    }

    public Task<FlowOwnerChange> ChangeOwnerAsync(string flowId, ReplicaProcess? from, ReplicaProcess to, CancellationToken ct) =>
        FlowAdoption.ChangeOwnerAsync(
            db,
            FlowKey(flowId),
            from,
            to,
            raw => Read(raw, flowId),
            state => state.Owner,
            WithOwner);

    private static string WithOwner(ConfigFlowState state, ReplicaProcess? owner) =>
        JsonSerializer.Serialize(state with { Owner = owner }, JsonOpts);

    private ConfigFlowState? Read(string raw, string flowId)
    {
        try
        {
            return JsonSerializer.Deserialize<ConfigFlowState>(raw, JsonOpts);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize config flow state for flow {FlowId}. Treating as missing.", LogValue.Safe(flowId));
            return null;
        }
    }

    public async Task DeleteAsync(string flowId, CancellationToken ct)
    {
        var state = await GetAsync(flowId, ct);
        var batch = db.CreateBatch();
        var delTask = batch.KeyDeleteAsync(FlowKey(flowId));
        var deadlineTask = batch.SortedSetRemoveAsync(DeadlinesKey, flowId);
        Task<bool> sremTask = Task.FromResult(false);
        if (state != null)
        {
            sremTask = batch.SetRemoveAsync(UserFlowSetKey(state.UserId), flowId);
        }
        batch.Execute();
        await Task.WhenAll(delTask, sremTask, deadlineTask);
    }

    public async Task<IReadOnlyList<string>> GetFlowsPastDeadlineAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        var due = await db.SortedSetRangeByScoreAsync(
            DeadlinesKey, double.NegativeInfinity, now.ToUnixTimeMilliseconds(), Exclude.None, Order.Ascending, 0, limit);
        return due.Where(m => !m.IsNull).Select(m => m.ToString()).ToArray();
    }

    public async Task<DateTimeOffset?> GetDeadlineAsync(string flowId, CancellationToken ct)
    {
        var score = await db.SortedSetScoreAsync(DeadlinesKey, flowId);
        return score is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds((long)ms) : null;
    }

    public async Task RemoveDeadlineAsync(string flowId, CancellationToken ct) =>
        await db.SortedSetRemoveAsync(DeadlinesKey, flowId);

    public async Task<bool> TryReserveUserFlowSlotAsync(Guid userId, string flowId, int cap, CancellationToken ct)
    {
        var key = (RedisKey)UserSlotsKey(userId);
        var slotTtl = SlotTtl;
        var now = clock.UtcNow.ToUnixTimeMilliseconds();

        for (var attempt = 0; attempt < 1 + MaxSlotFaults; attempt++)
        {
            long held = 0;
            try
            {
                var transaction = db.CreateTransaction();
                _ = transaction.SortedSetAddAsync(key, flowId, now, SortedSetWhen.NotExists);
                var counted = transaction.SortedSetLengthAsync(key);
                _ = transaction.KeyExpireAsync(key, slotTtl, ExpireWhen.HasNoExpiry);
                _ = transaction.KeyExpireAsync(key, slotTtl, ExpireWhen.GreaterThanCurrentExpiry);
                if (!await transaction.ExecuteAsync())
                {
                    continue;
                }
                held = await counted;
            }
            catch (Exception) when (attempt < MaxSlotFaults)
            {
                continue;
            }
            catch (Exception)
            {
                await ReleaseSlotOnceAsync(userId, flowId);
                throw;
            }

            if (held <= cap)
            {
                return true;
            }

            await ReleaseUserFlowSlotAsync(userId, flowId, ct);
            return false;
        }

        logger.LogWarning("Reservation for user {UserId} flow {FlowId} spent every attempt on a rejected EXEC.",
            userId, LogValue.Safe(flowId));
        return false;
    }

    public async Task ReleaseUserFlowSlotAsync(Guid userId, string flowId, CancellationToken ct)
    {
        var key = (RedisKey)UserSlotsKey(userId);
        Exception? lastFault = null;
        for (var attempt = 0; attempt < 1 + MaxSlotFaults; attempt++)
        {
            try
            {
                await db.SortedSetRemoveAsync(key, flowId, CommandFlags.None);
                return;
            }
            catch (Exception ex)
            {
                lastFault = ex;
            }
        }

        logger.LogWarning(lastFault,
            "Failed to release the config flow slot for user {UserId} flow {FlowId} on every attempt. Reconciliation frees it.",
            userId, LogValue.Safe(flowId));
    }

    private async Task ReleaseSlotOnceAsync(Guid userId, string flowId)
    {
        try
        {
            await db.SortedSetRemoveAsync((RedisKey)UserSlotsKey(userId), flowId, CommandFlags.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to hand back the config flow slot for user {UserId} flow {FlowId}.", userId, LogValue.Safe(flowId));
        }
    }

    public async Task<long> GetUserFlowCountAsync(Guid userId, CancellationToken ct)
        => await db.SortedSetLengthAsync(UserSlotsKey(userId));

    public async Task<int> ReconcileUserFlowSlotsAsync(Guid userId, IReadOnlyCollection<string> activeFlowIds, CancellationToken ct)
    {
        var key = (RedisKey)UserSlotsKey(userId);
        var held = await db.SortedSetRangeByRankWithScoresAsync(key);
        var heldIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in held)
        {
            if (!entry.Element.IsNull) heldIds.Add(((string)entry.Element)!);
        }

        var changed = 0;
        var now = clock.UtcNow.ToUnixTimeMilliseconds();

        foreach (var flowId in activeFlowIds)
        {
            if (heldIds.Contains(flowId)) continue;

            var flowTtl = await db.KeyTimeToLiveAsync(FlowKey(flowId));
            var adopt = db.CreateTransaction();
            adopt.AddCondition(Condition.KeyExists(FlowKey(flowId)));
            _ = adopt.SortedSetAddAsync(key, flowId, now, SortedSetWhen.NotExists);
            _ = adopt.KeyExpireAsync(key, SlotTtl, ExpireWhen.HasNoExpiry);
            if (flowTtl is { } remaining && remaining > TimeSpan.Zero)
            {
                _ = adopt.KeyExpireAsync(key, remaining * 2, ExpireWhen.GreaterThanCurrentExpiry);
            }

            if (await adopt.ExecuteAsync())
            {
                changed++;
            }
        }

        var staleBefore = now - (long)StaleSlotAge.TotalMilliseconds;
        var candidates = held
            .Where(e => !e.Element.IsNull && e.Score <= staleBefore && !activeFlowIds.Contains(((string)e.Element)!))
            .Select(e => e.Element)
            .ToArray();
        if (candidates.Length == 0)
        {
            return changed;
        }

        var pipeline = db.CreateBatch();
        var existTasks = candidates.Select(c => pipeline.KeyExistsAsync((RedisKey)FlowKey(((string)c)!))).ToArray();
        pipeline.Execute();
        var existResults = await Task.WhenAll(existTasks);

        var missing = candidates.Where((_, i) => !existResults[i]).ToArray();
        if (missing.Length > 0)
        {
            changed += (int)await db.SortedSetRemoveAsync(key, missing);
        }
        return changed;
    }

    public async Task<IReadOnlyList<string>> GetActiveFlowIdsForUserAsync(Guid userId, CancellationToken ct)
    {
        var setKey = UserFlowSetKey(userId);
        var members = await db.SetMembersAsync(setKey);
        if (members.Length == 0) return Array.Empty<string>();

        var flowKeys = members
            .Where(m => !m.IsNull)
            .Select(m => (RedisKey)FlowKey(m.ToString()))
            .ToArray();

        if (flowKeys.Length == 0) return Array.Empty<string>();

        var pipeline = db.CreateBatch();
        var existTasks = flowKeys.Select(k => pipeline.KeyExistsAsync(k)).ToArray();
        pipeline.Execute();
        var existResults = await Task.WhenAll(existTasks);

        var active = new List<string>(members.Length);
        for (var i = 0; i < members.Length; i++)
        {
            if (!members[i].IsNull && existResults[i])
            {
                active.Add(members[i].ToString());
            }
            else if (!members[i].IsNull)
            {
                await db.SetRemoveAsync(setKey, members[i]);
            }
        }
        return active;
    }
}
