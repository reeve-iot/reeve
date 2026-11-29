using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Common;
using Reeve.Application.Repairs;
using Reeve.Contracts.Serialization;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Plugins.Repairs;

public sealed class RedisRepairFlowSessionStore(
    IConnectionMultiplexer redis,
    ILogger<RedisRepairFlowSessionStore> logger) : IRepairFlowSessionStore
{
    private readonly IDatabase db = redis.GetDatabase();
    private static readonly JsonSerializerOptions JsonOpts = JsonSerializerOptionsDefaults.CanonicalWire;

    internal static readonly TimeSpan SessionTtl = TimeSpan.FromMinutes(15);

    internal static string SessionKey(string flowId) => $"repairflow:{flowId}";

    public async Task<RepairFlowSession?> GetAsync(string flowId, CancellationToken cancellationToken)
    {
        var json = await db.StringGetAsync(SessionKey(flowId));
        return json.IsNullOrEmpty ? null : Read(json!, flowId);
    }

    public Task<FlowOwnerChange> ChangeOwnerAsync(
        string flowId, ReplicaProcess? from, ReplicaProcess to, CancellationToken cancellationToken) =>
        FlowAdoption.ChangeOwnerAsync(
            db,
            SessionKey(flowId),
            from,
            to,
            raw => Read(raw, flowId),
            session => session.Owner,
            WithOwner);

    private static string WithOwner(RepairFlowSession session, ReplicaProcess? owner) =>
        JsonSerializer.Serialize(session with { Owner = owner }, JsonOpts);

    private RepairFlowSession? Read(string raw, string flowId)
    {
        try
        {
            return JsonSerializer.Deserialize<RepairFlowSession>(raw, JsonOpts);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deserialize repair-flow session {FlowId}. Treating as missing.", LogValue.Safe(flowId));
            return null;
        }
    }

    public Task CreateAsync(RepairFlowSession session, CancellationToken cancellationToken) =>
        FlowAdoption.CreateAsync(
            db, SessionKey(session.FlowId), JsonSerializer.Serialize(session, JsonOpts), SessionTtl);

    public async Task SetAsync(RepairFlowSession session, ReplicaProcess owner, CancellationToken cancellationToken)
    {
        var write = await FlowAdoption.UpdateAsOwnerAsync(
            db, SessionKey(session.FlowId), session, SessionTtl, raw => Read(raw, session.FlowId), s => s.Owner, WithOwner, owner);
        switch (write.Outcome)
        {
            case FlowWrite.Gone:
                throw new RepairFlowNotFoundException(session.FlowId);
            case FlowWrite.NotOwner:
                throw Refused(session.FlowId, "step write", write.Stored, owner);
        }
    }

    private FlowOwnerLostException Refused(string flowId, string write, ReplicaProcess? stored, ReplicaProcess owner)
    {
        logger.LogWarning("Repair flow {FlowId}: a {Write} was refused. The recorded owner is {StoredOwner}; this process is {Owner}.",
            LogValue.Safe(flowId), write, stored, owner);
        return new FlowOwnerLostException(flowId);
    }

    public async Task RemoveAsOwnerAsync(string flowId, ReplicaProcess owner, CancellationToken cancellationToken)
    {
        var removal = await FlowAdoption.RemoveAsOwnerAsync(db, SessionKey(flowId), raw => Read(raw, flowId), s => s.Owner, owner);
        if (removal.Outcome == FlowWrite.NotOwner)
            throw Refused(flowId, "step end", removal.Stored, owner);
    }

    public async Task RemoveAsync(string flowId, CancellationToken cancellationToken)
    {
        await db.KeyDeleteAsync(SessionKey(flowId));
    }
}
