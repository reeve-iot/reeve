using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolForwardOutcomes
{
    public static JsonElement Result(
        ReplicaRelayOutcome outcome,
        Func<string, PooledPluginCallException> failure,
        Func<TimeoutException> unconfirmed) => outcome switch
    {
        ReplicaRelayOutcome.Answered answered => Answer(answered.Reply, failure),
        ReplicaRelayOutcome.TargetGone => throw failure(PoolForwardCodes.Gone),
        ReplicaRelayOutcome.NotTaken => throw failure(PoolForwardCodes.NotTaken),
        ReplicaRelayOutcome.NoAnswer => throw unconfirmed(),
        _ => throw failure(PoolForwardCodes.Failed),
    };

    private static JsonElement Answer(string reply, Func<string, PooledPluginCallException> failure)
    {
        var answer = ReadAnswer(reply, failure);
        return answer.Status switch
        {
            PoolForwardWire.Ok when answer.Body is { } body => body,
            PoolForwardWire.Failed when answer.Code is { } code => throw new PoolCallException(code, answer.Message ?? string.Empty, answer.Data),
            PoolForwardWire.Refused => throw failure(PoolForwardCodes.Refused),
            PoolForwardWire.Unreadable => throw failure(PoolForwardCodes.NotTaken),
            PoolForwardCodes.Gone or PoolForwardCodes.NotHost or PoolForwardCodes.HostFenced or PoolForwardCodes.NotAdmitted
                or PoolForwardCodes.BuildMismatch or PoolForwardCodes.TooLarge => throw failure(answer.Status),
            _ => throw failure(PoolForwardCodes.Failed),
        };
    }

    private static PoolForwardAnswer ReadAnswer(string reply, Func<string, PooledPluginCallException> failure)
    {
        try
        {
            return PoolForwardWire.ReadAnswer(reply);
        }
        catch (JsonException)
        {
            throw failure(PoolForwardCodes.Failed);
        }
    }
}
