using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.Ask;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

internal sealed class PoolForwardRig
{
    public const string PoolId = "garage";

    public PoolForwardRig(int maxPayloadBytes = 1024 * 1024)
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

        HostTargets.Targets.Returns([CameraTargets.Open, PoolForwardTargets.OAuthRefreshContextRead, PoolForwardTargets.InstanceReload, PoolForwardTargets.ReloadPreviewRead]);
        Plugin.BoundReplica.Returns(ReplicaId);
        Replicas.Find(ReplicaId).Returns(new PoolReplica(PoolId, ReplicaId, 1, Caller, CancellationToken.None));
        Plugins.GetPluginIncarnation(InstanceId).Returns(new PluginIncarnation(Plugin, Incarnation));
        Plugins.GetPlugin(InstanceId).Returns(Plugin);
        Plugins.IsPermissionGranted(InstanceId, Arg.Any<string>()).Returns(true);
        Host = new PoolForwardHost(
            HostRelay, new PoolCalls(() => Replicas), Eligibility, new Lazy<IPluginInstanceManager>(Plugins),
            [HostTargets], Time, NullLogger<PoolForwardHost>.Instance);
        SenderRouter.SendOverhead.Returns(TimeSpan.FromSeconds(4));
        Sender = new PoolForwardSender(SenderRouter);
        Destination = new PoolForwardDestination(HostRelay.Local, PoolId, ReplicaId.Value, InstanceId, Incarnation);
        SenderRouter.AskOwnerAsync(
                Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns(async call => (OwnerAnswer)new OwnerAnswer.Ran(
                await Host.HandleAsync(call.ArgAt<string>(2), call.ArgAt<CancellationToken>(4))));
    }

    public const long Incarnation = 7;

    public PoolForwardHost HostOver(params IForwardHostTargets[] sets) =>
        new(HostRelay, new PoolCalls(() => Replicas), Eligibility, new Lazy<IPluginInstanceManager>(Plugins), sets, Time, NullLogger<PoolForwardHost>.Instance);

    public ReplicaRelayEnvelope Envelope { get; }

    public IReplicaRequestRelay HostRelay { get; } = Substitute.For<IReplicaRequestRelay>();

    public IReplicaRequestRelay SenderRelay { get; } = Substitute.For<IReplicaRequestRelay>();

    public IOwnerRouter SenderRouter { get; } = Substitute.For<IOwnerRouter>();

    public IPoolReplicas Replicas { get; } = Substitute.For<IPoolReplicas>();

    public IPoolCaller Caller { get; } = Substitute.For<IPoolCaller>();

    public IPluginInstanceManager Plugins { get; } = Substitute.For<IPluginInstanceManager>();

    public IPooledInstance Plugin { get; } = Substitute.For<IPooledInstance>();

    public IForwardHostTargets HostTargets { get; } = Substitute.For<IForwardHostTargets>();

    public ReplicaEligibility Eligibility { get; } = new();

    public FakeTimeProvider Time { get; } = new(RemoteRoster.Now);

    public PoolReplicaId ReplicaId { get; } = PoolReplicaId.New();

    public Guid InstanceId { get; } = Guid.NewGuid();

    public PoolForwardHost Host { get; }

    public PoolForwardSender Sender { get; }

    public PoolForwardDestination Destination { get; }

    public PoolForwardRequest Request(string target = InputTargets.Resync, string? build = null, JsonElement? body = null, long deadlineMilliseconds = 30_000) =>
        new(build ?? Reeve.PluginHost.Protocol.PoolBuild.Current, PoolId, ReplicaId.Value, InstanceId, Incarnation, target,
            body ?? Json("{\"instanceId\":\"x\"}"), deadlineMilliseconds);

    public Task<string> HandleAsync(PoolForwardRequest request, CancellationToken cancellationToken = default) =>
        Host.HandleAsync(PoolForwardWire.WriteRequest(request), cancellationToken);

    public static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    public static PoolForwardAnswer Answer(string reply) => PoolForwardWire.ReadAnswer(reply);

    public void PoolAnswers(string json) =>
        Caller.CallAsync(
                Arg.Any<string>(), Arg.Any<JsonElement>(), Arg.Any<JsonTypeInfo<JsonElement>>(), Arg.Any<JsonTypeInfo<JsonElement>>(),
                Arg.Any<PoolCallOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Json(json)));

    public void PoolFails(Exception exception) =>
        Caller.CallAsync(
                Arg.Any<string>(), Arg.Any<JsonElement>(), Arg.Any<JsonTypeInfo<JsonElement>>(), Arg.Any<JsonTypeInfo<JsonElement>>(),
                Arg.Any<PoolCallOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<JsonElement>(exception));

    public IEnumerable<NSubstitute.Core.ICall> Asks() =>
        SenderRouter.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IOwnerRouter.AskOwnerAsync));

    public void RouterAnswers(OwnerAnswer answer) =>
        SenderRouter.AskOwnerAsync(
                Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(answer));

    public IEnumerable<NSubstitute.Core.ICall> PoolCalls() =>
        Caller.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IPoolCaller.CallAsync));
}
