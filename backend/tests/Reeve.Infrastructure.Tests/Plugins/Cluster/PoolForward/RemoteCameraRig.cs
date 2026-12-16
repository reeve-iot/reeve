using System.Collections.Concurrent;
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
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

internal sealed class RemoteCameraRig : IAsyncDisposable
{
    private readonly ConcurrentQueue<string> forwarded = new();
    private PoolForwardHost host = null!;

    private RemoteCameraRig(PooledRig pool, PooledRig.RigInstance instance, ProbeFile probe)
    {
        Pool = pool;
        Instance = instance;
        Probe = probe;
    }

    public PooledRig Pool { get; }

    public PooledRig.RigInstance Instance { get; }

    public ProbeFile Probe { get; }

    public PooledBinding Binding { get; private set; } = null!;

    public FakeTimeProvider Time { get; } = new(RemoteRoster.Now);

    public ReplicaProcess ForwarderProcess { get; } = new("forwarder", Guid.NewGuid());

    public ReplicaProcess HostProcess { get; } = new("host", Guid.NewGuid());

    public IReplicaRequestRelay ForwarderRelay { get; } = Substitute.For<IReplicaRequestRelay>();

    public IOwnerRouter ForwarderRouter { get; } = Substitute.For<IOwnerRouter>();

    public IReplicaRequestRelay HostRelay { get; } = Substitute.For<IReplicaRequestRelay>();

    public ReplicaEligibility ForwarderEligibility { get; } = new();

    public PoolCallbackSessions Callbacks { get; private set; } = null!;

    public RemoteWebRtcHostSessions HostSessions { get; private set; } = null!;

    public PooledRemotePlugin Remote { get; private set; } = null!;

    public Func<string, string, CancellationToken, Task<OwnerAnswer?>>? ForwardOverride { get; set; }

    public Func<string, CancellationToken, Task<ReplicaRelayOutcome>>? CallbackOverride { get; set; }

    public IReadOnlyList<string> Forwarded => [.. forwarded];

    public ICameraWebRtcSource Source => Remote.TryGetCapability<ICameraWebRtcSource>()!;

    public static async Task<RemoteCameraRig> StartAsync(params (string Key, string Value)[] config)
    {
        var pool = await PooledRig.StartAsync(hostSets: rig => [new CameraHostEndpoints(new HostEndpoints(rig.Bindings, rig.BackendLog), rig.Handles)]);
        var probe = pool.NewProbe();
        var given = config.ToDictionary(pair => pair.Key, pair => pair.Value);
        given.TryAdd("webrtc", "open");
        given["probe"] = probe.Path;
        var instance = pool.NewInstance([.. given.Select(pair => (pair.Key, pair.Value))]);
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        var rig = new RemoteCameraRig(pool, instance, probe) { Binding = instance.Binding! };
        rig.Wire();
        return rig;
    }

    private void Wire()
    {
        var envelope = new ReplicaRelayEnvelope(new EphemeralDataProtectionProvider());
        foreach (var relay in new[] { ForwarderRelay, HostRelay })
        {
            relay.SendOverhead.Returns(TimeSpan.FromSeconds(4));
            relay.MaxPayloadBytes.Returns(1024 * 1024);
            relay.RequestSize(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(call => envelope.SealedRequestSize(call.ArgAt<string>(0), call.ArgAt<string>(1), call.ArgAt<bool>(2)));
            relay.AnswerSize(Arg.Any<string>()).Returns(call => envelope.SealedAnswerSize(call.ArgAt<string>(0)));
        }

        ForwarderRelay.Local.Returns(ForwarderProcess);
        HostRelay.Local.Returns(HostProcess);
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPluginIncarnation(Instance.InstanceId).Returns(new PluginIncarnation(Instance.Plugin, Incarnation));
        manager.GetPlugin(Instance.InstanceId).Returns(Instance.Plugin);
        manager.IsPermissionGranted(Instance.InstanceId, Arg.Any<string>()).Returns(true);
        HostSessions = new RemoteWebRtcHostSessions(HostRelay, new Lazy<IPluginInstanceManager>(manager), Time, NullLoggerFactory.Instance);
        host = new PoolForwardHost(
            HostRelay, new PoolCalls(() => Pool.Replicas), new ReplicaEligibility(), new Lazy<IPluginInstanceManager>(manager),
            [HostSessions], Time, NullLogger<PoolForwardHost>.Instance);
        Callbacks = new PoolCallbackSessions(ForwarderRelay, ForwarderEligibility, Time, NullLogger<PoolCallbackSessions>.Instance);
        ForwarderRouter.SendOverhead.Returns(TimeSpan.FromSeconds(4));
        ForwarderRouter.AskOwnerAsync(
                Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var payload = call.ArgAt<string>(2);
                var target = PoolForwardWire.ReadRequest(payload).Target;
                forwarded.Enqueue(target);
                var overridden = ForwardOverride is { } over ? await over(target, payload, call.ArgAt<CancellationToken>(4)) : null;
                var outcome = overridden ?? new OwnerAnswer.Ran(await host.HandleAsync(payload, call.ArgAt<CancellationToken>(4)));
                Completed(target);
                return outcome;
            });
        HostRelay.SendWithoutRosterAsync(
                Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(async call => CallbackOverride is { } over
                ? await over(call.ArgAt<string>(2), call.ArgAt<CancellationToken>(5))
                : new ReplicaRelayOutcome.Answered(await Callbacks.HandleAsync(call.ArgAt<string>(2), call.ArgAt<CancellationToken>(5))));
        var remoteRig = new RemotePluginRig(InstanceContracts.CameraWebRtc);
        var entry = new RemoteEntry(
            Instance.InstanceId,
            RemotePluginRig.TypeId,
            PoolForwardRig.PoolId,
            Pool.ReplicaId.Value,
            HostProcess,
            Incarnation,
            new HashSet<string>(StringComparer.Ordinal) { InstanceContracts.CameraWebRtc },
            null,
            null,
            null,
            null,
            false);
        Remote = remoteRig.Factory.CreateRemote(entry, new PoolForwardSender(ForwarderRouter), remoteRig.Forgotten.Add, RemotePluginRig.Interval, Callbacks);
        Entry = entry;
    }

    private readonly List<string> completed = [];
    private readonly List<(string Target, TaskCompletionSource Signal)> waiters = [];

    private void Completed(string target)
    {
        lock (completed)
        {
            completed.Add(target);
            foreach (var waiter in waiters.Where(waiter => waiter.Target == target).ToList())
            {
                waiters.Remove(waiter);
                waiter.Signal.TrySetResult();
            }
        }
    }

    public Task WaitForForwardAnsweredAsync(string target)
    {
        lock (completed)
        {
            if (completed.Contains(target))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((target, signal));
            return signal.Task.GuardedAsync($"the forward of {target} to be answered");
        }
    }

    public const long Incarnation = 1;

    public Task<string> HostHandleAsync(string payload, CancellationToken cancellationToken) => host.HandleAsync(payload, cancellationToken);

    public RemoteEntry Entry { get; private set; } = null!;

    public async Task<CameraWebRtcOpening> OpenAsync(string source, ICameraSignalSink viewer, CancellationToken cancellationToken = default) =>
        await Source.OpenWebRtcSessionAsync(source, new CameraWebRtcSessionOptions(), viewer, cancellationToken).AsTask().GuardedAsync($"the open of {source}");

    public async ValueTask DisposeAsync() => await Pool.DisposeAsync();
}
