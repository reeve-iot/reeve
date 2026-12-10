using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledSinkAndPeerEndToEndTests(PoolTransport transport) : PooledManagerTestBase, IAsyncLifetime
{
    private protected const string FixtureTypeId = "pool-fixture";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<Guid, PoolHostFakes> hosts = new();
    private readonly List<ProbeFile> probes = [];
    private readonly string gateDirectory = Directory.CreateTempSubdirectory("pool-gate-").FullName;
    private protected PoolHostContainer container = null!;
    private protected PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        container = PoolHostContainer.Build(new PoolHostContainerOptions { Transport = transport, PluginsDirectory = _root });
        manager = NewManager(pooledTypes: container.Types);
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .Returns(call => HostOf(call.Arg<PluginHostServicesContext>().InstanceId).Host);
        InstallPoolFixture();
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
        }
        finally
        {
            try
            {
                await container.DisposeAsync();
            }
            finally
            {
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }

                Directory.Delete(gateDirectory, true);
            }
        }
    }

    [Fact]
    public async Task A_notification_reaches_the_plugin_in_the_pool_process()
    {
        await StartInstanceAsync(_instanceId, []);
        var sink = PluginCapabilities.Of<INotificationSink>(manager.GetOutputPlugin(_instanceId))!;

        await sink.SendNotificationAsync("hello", "world", "info", null, CancellationToken.None).WaitAsync(HangGuard);
        var tests = await sink.TestNotificationAsync("hello", "world", null, null, CancellationToken.None).WaitAsync(HangGuard);

        await HostOf(_instanceId).Events.Received(1).DeviceStateChangedAsync("notifications", "{\"title\":\"hello\",\"message\":\"world\"}", Arg.Any<CancellationToken>());
        tests.Should().ContainSingle().Which.Should().Be(new NotificationChannelResult("fixture", true, null));
    }

    [Fact]
    public async Task A_notification_that_fails_in_the_plugin_throws()
    {
        await StartInstanceAsync(_instanceId, []);
        var sink = PluginCapabilities.Of<INotificationSink>(manager.GetOutputPlugin(_instanceId))!;

        var send = () => sink.SendNotificationAsync("fail", "world", null, null, CancellationToken.None).WaitAsync(HangGuard);

        var failure = await send.Should().ThrowAsync<PooledPluginCallException>();
        failure.Which.Code.Should().Be(PluginCallCodes.PluginFailed);
        failure.Which.Message.Should().Contain("notification refused");
    }

    [Fact]
    public async Task A_pooled_plugin_calls_a_pooled_peer_of_its_type_and_the_peer_answers_from_the_pool_process()
    {
        var (answer, callerId, replica) = await CallPeerAsync();

        answer.Should().Be($"{replica.ProcessId}:{FixtureTypeId}:{callerId:N}:x");
    }

    private protected async Task<(string Answer, Guid CallerId, PoolReplica Replica)> CallPeerAsync()
    {
        var peerId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        AddInstance(peerId, "Peer");
        AddInstance(callerId, "Caller");
        var peerReplica = await StartInstanceAsync(peerId, [("peer", "process")]);
        var arg = JsonSerializer.Serialize(new { pluginTypeId = FixtureTypeId, payload = "x", background = true }, JsonSerializerOptions.Web);
        var gate = Path.Combine(gateDirectory, "invoke");
        var callerProbe = NewProbe();
        SetConfig(callerId, [("probe", callerProbe.Path), ("facade", "peers.invoke"), ("facade-arg", arg), ("facade-gate", gate)]);
        RequireOk(await manager.StartInstanceWithResultAsync(callerId, CancellationToken.None).WaitAsync(HangGuard));
        await WaitForProbeLineAsync(callerProbe, $"started {peerReplica.ProcessId}");
        File.WriteAllText(gate, "go");
        await callerProbe.WaitForLineAsync("background-done").WaitAsync(HangGuard);

        var outcome = FacadeOutcome.Of(callerProbe)[^1];
        outcome.Failed.Should().BeFalse(string.Join(" | ", callerProbe.Lines()));
        return (JsonSerializer.Deserialize<string>(outcome.Json)!, callerId, peerReplica);
    }

    private protected async Task<PoolReplica> StartInstanceAsync(Guid instanceId, (string Key, string Value)[] config)
    {
        var probe = NewProbe();
        SetConfig(instanceId, [.. config, ("probe", probe.Path)]);
        RequireOk(await manager.StartInstanceWithResultAsync(instanceId, CancellationToken.None).WaitAsync(HangGuard));
        var replica = await container.ReplicaAsync().WaitAsync(HangGuard);
        await WaitForProbeLineAsync(probe, $"started {replica.ProcessId}");
        return replica;
    }

    private ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private void AddInstance(Guid instanceId, string name)
    {
        using var db = NewDb();
        db.PluginInstances.Add(new PluginInstance(instanceId, FixtureTypeId, name, true, DateTimeOffset.UtcNow));
        db.SaveChanges();
    }

    private PoolHostFakes HostOf(Guid instanceId) => hosts.GetOrAdd(instanceId, id =>
    {
        var fakes = PoolHostFakes.Create();
        fakes.Host.Has<IPeerPluginInvoke>().Returns(true);
        fakes.Host.TryGet<IPeerPluginInvoke>().Returns(new PluginPeerInvokeAccess(id, manager, fakes.Audit));
        return fakes;
    });

    private static async Task WaitForProbeLineAsync(ProbeFile probe, string line)
    {
        try
        {
            await probe.WaitForLineAsync(line).WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for the probe line '{line}'; the probe holds: {string.Join(" | ", probe.Lines())}");
        }
    }

    private static async Task Guarded(Task waited, string waitedFor)
    {
        try
        {
            await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
        }
    }
}

public sealed class PooledSinkAndPeerEndToEndTestsOverPipes() : PooledSinkAndPeerEndToEndTests(PoolTransport.Pipes);

public sealed class PooledSinkAndPeerEndToEndTestsOverWebSocket() : PooledSinkAndPeerEndToEndTests(PoolTransport.WebSocket)
{
    [Fact]
    public async Task A_peer_call_between_two_instances_runs_in_the_connecting_process()
    {
        var (answer, callerId, replica) = await CallPeerAsync();

        replica.PoolId.Should().Be(PoolHostContainer.ConnectingPoolId);
        answer.Should().Be($"{container.ConnectedProcess!.ProcessId}:{FixtureTypeId}:{callerId:N}:x");
    }
}
