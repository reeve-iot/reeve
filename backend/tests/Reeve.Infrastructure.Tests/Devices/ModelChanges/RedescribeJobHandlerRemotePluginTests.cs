using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class RedescribeJobHandlerRemotePluginTests
{
    private readonly DeviceModelRedescribeSource source = new(Guid.NewGuid(), "sensor-1", Guid.NewGuid());
    private readonly IInputPlugin remote = Substitute.For<IInputPlugin>();
    private readonly IPluginInstanceManager plugins = Substitute.For<IPluginInstanceManager>();
    private readonly IDeviceModelJobStore store = Substitute.For<IDeviceModelJobStore>();
    private readonly IReplicaRequestRelay relay = Substitute.For<IReplicaRequestRelay>();
    private readonly DeviceModelJob job = new(
        Guid.NewGuid(), DeviceModelJobKinds.Redescribe, Guid.NewGuid(), Guid.NewGuid(), "{}", Guid.NewGuid(), null, null,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1));

    public RedescribeJobHandlerRemotePluginTests()
    {
        plugins.GetInputPlugin(source.PluginInstanceId).Returns(remote);
        plugins.GetDeviceEventSink(source.PluginInstanceId).Returns((IDeviceEventSink?)null);
    }

    private RedescribeJobHandler Handler()
    {
        var resolver = Substitute.For<IDeviceModelRedescribeSourceResolver>();
        resolver.ResolveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<DeviceModelRedescribeSource?>(source));
        return new RedescribeJobHandler(resolver, plugins, store, relay,
            Options.Create(new DeviceModelOptions { RedescribeCallTimeout = TimeSpan.FromSeconds(5) }),
            NullLogger<RedescribeJobHandler>.Instance);
    }

    [Fact]
    public async Task A_peer_that_has_the_instance_only_as_a_remote_object_answers_not_owner_and_does_not_ask_the_plugin()
    {
        var reply = await Handler().HandlePeerAsync(job, CancellationToken.None);

        reply.Should().Be("not-owner");
        await remote.DidNotReceiveWithAnyArgs().RedescribeDeviceAsync(default!, default!, default);
    }

    [Fact]
    public async Task A_redescribe_on_a_backend_that_has_the_instance_only_as_a_remote_object_still_walks_to_the_peers_and_asks_no_plugin()
    {
        relay.ListLivePeersAsync().Returns(Task.FromResult<IReadOnlyList<string>>(["peer"]));
        relay.SendToReplicaAsync("peer", "device.redescribe", Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<ReplicaRelayOutcome>(new ReplicaRelayOutcome.Answered("unchanged")));

        await Handler().HandleAsync(job, CancellationToken.None);

        await relay.Received(1).SendToReplicaAsync("peer", "device.redescribe", Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await remote.DidNotReceiveWithAnyArgs().RedescribeDeviceAsync(default!, default!, default);
    }
}
