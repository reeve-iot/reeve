using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class RemotePluginFlowsTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly RemotePluginRig rig = new(InstanceContracts.Actions);
    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();
    private readonly PooledRemotePlugin remote;

    public RemotePluginFlowsTests()
    {
        remote = rig.Plugin;
        var id = rig.Forward.InstanceId;
        instances.GetPlugin(id).Returns(remote);
        instances.GetLoadedOrRemotePlugin(id).Returns(remote);
    }

    private PluginFlows Flows() => new(
        new InProcessPluginFlows(rig.Registry, instances),
        new PooledPluginFlows(Substitute.For<IPooledScopes>(), instances, rig.Registry, TimeProvider.System, NullLogger<PooledPluginFlows>.Instance),
        rig.Registry,
        instances);

    [Fact]
    public async Task An_action_started_on_a_remote_pooled_instance_is_forwarded_to_the_host_by_the_pooled_branch()
    {
        rig.Forward.PoolFails(new PoolCallException(PluginCallCodes.FlowUnknown, "no such action"));

        var answer = await Flows().ActionStartAsync(rig.Forward.InstanceId, "pair", CancellationToken.None);

        answer.Should().BeEquivalentTo(Reeve.Infrastructure.Plugins.Flows.FlowAnswer<Reeve.PluginAbstractions.Configuration.ConfigFlowStep>.Missing(FlowLookup.UnknownFlow));
        rig.Forward.PoolCalls().Select(call => call.GetArguments()[0]).Should().Equal(FlowTargets.ActionStart);
    }

    [Fact]
    public async Task The_end_of_an_action_flow_of_a_remote_pooled_instance_is_forwarded_to_the_host()
    {
        rig.Forward.PoolAnswers("{}");

        await Flows().ActionEndedAsync(rig.Forward.InstanceId, "pair", "flow-1", Reeve.PluginAbstractions.Configuration.ConfigFlowEndReason.Aborted, CancellationToken.None);

        rig.Forward.PoolCalls().Select(call => call.GetArguments()[0]).Should().Equal(FlowTargets.ActionEnded);
    }

    [Fact]
    public async Task The_actions_of_a_remote_pooled_instance_come_from_its_forwarded_menu()
    {
        rig.Forward.PoolAnswers("{\"views\":null,\"navigation\":null,\"actions\":[{\"actionId\":\"pair\",\"label\":\"Pair\",\"requiredClientCapability\":null}],\"failures\":[]}");
        var flows = Flows();

        flows.Actions(rig.Forward.InstanceId).Should().BeEmpty();
        await remote.Menu.Settled.WaitAsync(Guard);

        flows.Actions(rig.Forward.InstanceId).Should().ContainSingle().Which.ActionId.Should().Be("pair");
    }

    public static TheoryData<string> NothingRan => new()
    {
        "gone", "not-host", "host_fenced", "not-admitted", "build_mismatch", "forward_not_taken", "forward_too_large",
    };

    [Theory]
    [MemberData(nameof(NothingRan))]
    public async Task An_action_start_the_host_did_not_run_is_refused_with_the_forward_code(string code)
    {
        var refusing = rig.Factory.CreateRemote(rig.Entry, new RefusingForward(code), rig.Forgotten.Add, RemotePluginRig.Interval, rig.Sessions);
        instances.GetPlugin(rig.Forward.InstanceId).Returns(refusing);

        var start = () => Flows().ActionStartAsync(rig.Forward.InstanceId, "pair", CancellationToken.None);

        var thrown = await start.Should().ThrowAsync<Reeve.Application.Plugins.PluginInstanceForwardRefusedException>();
        thrown.Which.ErrorCode.Should().Be(code);
    }

    private sealed class RefusingForward(string code) : Reeve.Infrastructure.Plugins.Cluster.PoolForward.IPoolForward
    {
        public Task<System.Text.Json.JsonElement> ForwardAsync(
            Reeve.Infrastructure.Plugins.Cluster.PoolForward.PoolForwardDestination destination,
            string target,
            System.Text.Json.JsonElement body,
            TimeSpan deadline,
            CancellationToken cancellationToken) =>
            Task.FromException<System.Text.Json.JsonElement>(new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException(code, "nothing ran"));
    }

    [Fact]
    public async Task An_action_start_whose_forward_failed_keeps_the_failure_a_local_pool_call_failure_would_be()
    {
        rig.Forward.SenderRouter.AskOwnerAsync(
                Arg.Any<Reeve.Application.Abstractions.OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Reeve.Application.Abstractions.OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns((Reeve.Application.Abstractions.OwnerAnswer)new Reeve.Application.Abstractions.OwnerAnswer.Unconfirmed(Reeve.Application.Abstractions.OwnerUnconfirmedReason.Fault));

        var start = () => Flows().ActionStartAsync(rig.Forward.InstanceId, "pair", CancellationToken.None);

        (await start.Should().ThrowAsync<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException>()).Which.Code.Should().Be("forward_failed");
    }

    [Fact]
    public async Task An_action_start_whose_forward_is_not_confirmed_keeps_the_timeout_a_local_pool_call_would_give()
    {
        rig.Forward.SenderRouter.AskOwnerAsync(
                Arg.Any<Reeve.Application.Abstractions.OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Reeve.Application.Abstractions.OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns((Reeve.Application.Abstractions.OwnerAnswer)new Reeve.Application.Abstractions.OwnerAnswer.Unconfirmed(Reeve.Application.Abstractions.OwnerUnconfirmedReason.NoAnswer));

        var start = () => Flows().ActionStartAsync(rig.Forward.InstanceId, "pair", CancellationToken.None);

        await start.Should().ThrowAsync<TimeoutException>();
    }
}
