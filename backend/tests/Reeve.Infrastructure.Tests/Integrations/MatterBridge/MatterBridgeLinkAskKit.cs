using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Ask;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class RoutingLinkAsk : IClusterAsk
{
    public enum AskMode
    {
        Deliver,

        NoOwner,

        NotTaken,

        TakenUnanswered,

        OwnerLost,

        AnsweredWithError,

        Throw,
    }

    public AskMode Mode { get; set; } = AskMode.Deliver;

    public IAskHandler? Owner { get; set; }

    public TestOwnedContext Tenure { get; } = new(MatterBridgeLinkOwnedUnit.Key);

    public List<(string Kind, string Key, TimeSpan Timeout)> Asks { get; } = [];

    public async Task<AskResult> AskAsync(
        string kind, string key, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Asks.Add((kind, key, timeout));
        switch (Mode)
        {
            case AskMode.NoOwner:
                return AskResult.NoOwner;
            case AskMode.NotTaken:
                return AskResult.NotTaken;
            case AskMode.TakenUnanswered:
                return AskResult.TakenUnanswered;
            case AskMode.OwnerLost:
                return AskResult.OwnerLost;
            case AskMode.AnsweredWithError:
                return AskResult.AnsweredWithError("handler failed");
            case AskMode.Throw:
                throw new TimeoutException("the relay could not publish the request");
        }

        if (Owner is null)
        {
            return AskResult.NoOwner;
        }

        try
        {
            return AskResult.Answered(
                await Owner.HandleAsync(new AskRequest(kind, key, request) { Owner = Tenure }, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return AskResult.AnsweredWithError(ex.Message);
        }
    }

    public Task<AskResult> AskMemberAsync(
        string replicaId, ReadOnlyMemory<byte> request, TimeSpan timeout, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The Matter link asks the owner of its key.");
}

internal static class MatterBridgeLinkAskKit
{
    public static ReplicaRelayEnvelope Envelope() => new(new EphemeralDataProtectionProvider());

    public static ReplicaProcessIdentity Identity(string replicaId)
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns(replicaId);
        return new ReplicaProcessIdentity(replica);
    }

    public static MatterBridgeLinkClient Client(RoutingLinkAsk ask, ReplicaRelayEnvelope envelope, string replicaId) =>
        new(new Lazy<IClusterAsk>(() => ask), envelope, Identity(replicaId), NullLogger<MatterBridgeLinkClient>.Instance);

    public static MatterBridgeLinkAskHandler Handler(IMatterBridgeIntegrationHost host, ReplicaRelayEnvelope envelope, string replicaId) =>
        new(host, Identity(replicaId), envelope, NullLogger<MatterBridgeLinkAskHandler>.Instance);
}
