using System.Text.Json;
using Reeve.Application.Abstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal sealed class PoolForwardSender(IReplicaRequestRelay relay) : IPoolForward
{
    public async Task<JsonElement> ForwardAsync(
        PoolForwardDestination destination, string target, JsonElement body, TimeSpan deadline, CancellationToken cancellationToken)
    {
        if (deadline <= TimeSpan.Zero && !PoolForwardBudget.IsInfinite(deadline))
            throw new ArgumentOutOfRangeException(nameof(deadline), "A deadline must be positive or infinite.");

        var payload = PoolForwardWire.WriteRequest(new PoolForwardRequest(
            PoolBuild.Current, destination.PoolId, destination.PoolReplicaId, destination.InstanceId, destination.Incarnation,
            target, body, PoolForwardBudget.Carried(deadline)));
        if (relay.RequestSize(PoolForwardWire.Kind, payload, processAddressed: true) > relay.MaxPayloadBytes)
            throw PoolForwardFailures.Of(PoolForwardCodes.TooLarge, destination);

        var answer = PoolForwardBudget.Answer(deadline, relay.SendOverhead);
        var outcome = await relay.SendWithoutRosterAsync(
            destination.Host, PoolForwardWire.Kind, payload, answer, PoolForwardBudget.Take(answer), cancellationToken).ConfigureAwait(false);
        return Result(outcome, destination);
    }

    private static JsonElement Result(ReplicaRelayOutcome outcome, PoolForwardDestination destination) => outcome switch
    {
        ReplicaRelayOutcome.Answered answered => Answer(answered.Reply, destination),
        ReplicaRelayOutcome.TargetGone => throw PoolForwardFailures.Of(PoolForwardCodes.Gone, destination),
        ReplicaRelayOutcome.NotTaken => throw PoolForwardFailures.Of(PoolForwardCodes.NotTaken, destination),
        ReplicaRelayOutcome.NoAnswer => throw PoolForwardFailures.Unconfirmed(destination),
        _ => throw PoolForwardFailures.Of(PoolForwardCodes.Failed, destination),
    };

    private static JsonElement Answer(string reply, PoolForwardDestination destination)
    {
        var answer = ReadAnswer(reply, destination);
        return answer.Status switch
        {
            PoolForwardWire.Ok when answer.Body is { } body => body,
            PoolForwardWire.Failed when answer.Code is { } code => throw new PoolCallException(code, answer.Message ?? string.Empty, answer.Data),
            PoolForwardWire.Refused => throw PoolForwardFailures.Of(PoolForwardCodes.Refused, destination),
            PoolForwardWire.Unreadable => throw PoolForwardFailures.Of(PoolForwardCodes.NotTaken, destination),
            PoolForwardCodes.Gone or PoolForwardCodes.NotHost or PoolForwardCodes.HostFenced or PoolForwardCodes.NotAdmitted
                or PoolForwardCodes.BuildMismatch or PoolForwardCodes.TooLarge => throw PoolForwardFailures.Of(answer.Status, destination),
            _ => throw PoolForwardFailures.Of(PoolForwardCodes.Failed, destination),
        };
    }

    private static PoolForwardAnswer ReadAnswer(string reply, PoolForwardDestination destination)
    {
        try
        {
            return PoolForwardWire.ReadAnswer(reply);
        }
        catch (JsonException)
        {
            throw PoolForwardFailures.Of(PoolForwardCodes.Failed, destination);
        }
    }
}
