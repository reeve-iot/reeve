using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Ask;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

internal sealed class PoolTypeForwardRig
{
    public const string PoolId = "garage";

    public const string PluginTypeId = "pool-fixture";

    public PoolTypeForwardRig(int maxPayloadBytes = 1024 * 1024, params IPoolTypeOperation[] operations)
    {
        Envelope = new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider());
        HostRelay.Local.Returns(new ReplicaProcess("host", Guid.NewGuid()));
        SenderRelay.Local.Returns(new ReplicaProcess("sender", Guid.NewGuid()));
        foreach (var relay in new[] { HostRelay, SenderRelay })
        {
            relay.SendOverhead.Returns(TimeSpan.FromSeconds(4));
            relay.MaxPayloadBytes.Returns(maxPayloadBytes);
            relay.RequestSize(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(call => Envelope.SealedRequestSize(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<bool>(2)));
            relay.AnswerSize(Arg.Any<string>()).Returns(call => Envelope.SealedAnswerSize(call.ArgAt<string>(0)));
        }

        Replicas.Find(ReplicaId).Returns(new PoolReplica(PoolId, ReplicaId, 1, Caller, CancellationToken.None));
        Operations = operations;
        Host = new PoolTypeForwardHost(HostRelay, new PoolCalls(() => Replicas, TestPoolLaunches.Child()), Eligibility, operations, Time, NullLogger<PoolTypeForwardHost>.Instance);
        Sender = new PoolTypeForwardSender(SenderRelay, new PoolCalls(() => Replicas, TestPoolLaunches.Child()));
        Destination = new PoolTypeForwardDestination(HostRelay.Local, PoolId, ReplicaId.Value, PluginTypeId);
        SenderRelay.SendWithoutRosterAsync(
                Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(async call => (ReplicaRelayOutcome)new ReplicaRelayOutcome.Answered(
                await Host.HandleAsync(call.ArgAt<string>(2), call.ArgAt<CancellationToken>(5))));
    }

    public IReadOnlyList<IPoolTypeOperation> Operations { get; }

    public ReplicaRelayEnvelope Envelope { get; }

    public IReplicaRequestRelay HostRelay { get; } = Substitute.For<IReplicaRequestRelay>();

    public IReplicaRequestRelay SenderRelay { get; } = Substitute.For<IReplicaRequestRelay>();

    public IPoolReplicas Replicas { get; } = Substitute.For<IPoolReplicas>();

    public IPoolCaller Caller { get; } = Substitute.For<IPoolCaller>();

    public ReplicaEligibility Eligibility { get; } = new();

    public FakeTimeProvider Time { get; } = new(RemoteRoster.Now);

    public PoolReplicaId ReplicaId { get; } = PoolReplicaId.New();

    public PoolTypeForwardHost Host { get; }

    public PoolTypeForwardSender Sender { get; }

    public PoolTypeForwardDestination Destination { get; }

    public PoolTypeForwardRequest Request(
        string operation = PoolTypeForwardOperations.AlertDeliver, string? build = null, JsonElement? body = null, long deadlineMilliseconds = 30_000) =>
        new(build ?? Reeve.PluginHost.Protocol.PoolBuild.Current, PoolId, ReplicaId.Value, PluginTypeId, operation, body ?? PoolForwardRig.Json("{\"x\":1}"), deadlineMilliseconds);

    public Task<string> HandleAsync(PoolTypeForwardRequest request, CancellationToken cancellationToken = default) =>
        Host.HandleAsync(PoolTypeForwardWire.WriteRequest(request), cancellationToken);

    public IEnumerable<NSubstitute.Core.ICall> Sends() =>
        SenderRelay.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IReplicaRequestRelay.SendWithoutRosterAsync));
}

internal sealed class FakePoolTypeOperation(string name, Func<PoolTypeForwardRequest, CancellationToken, Task<JsonElement>> run) : IPoolTypeOperation
{
    public string Name => name;

    public List<PoolTypeForwardRequest> Received { get; } = [];

    public Task<JsonElement> RunAsync(PoolTypeForwardRequest request, CancellationToken cancellationToken)
    {
        Received.Add(request);
        return run(request, cancellationToken);
    }

    public static FakePoolTypeOperation Answering(string name, string json) => new(name, (_, _) => Task.FromResult(PoolForwardRig.Json(json)));

    public static FakePoolTypeOperation Failing(string name, Exception exception) => new(name, (_, _) => Task.FromException<JsonElement>(exception));
}
