using Reeve.Application.Abstractions;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class PoolForwardAnswers
{
    public static string Failed(PoolCallException exception) =>
        PoolForwardWire.WriteAnswer(
            new PoolForwardAnswer(PoolForwardWire.Failed, null, exception.Code, PoolCallLimits.CutMessage(exception.Message), exception.Data));

    public static string Fitting(IReplicaRequestRelay relay, string answer) =>
        relay.AnswerSize(answer) > relay.MaxPayloadBytes ? PoolForwardWire.Of(PoolForwardCodes.TooLarge) : answer;
}
