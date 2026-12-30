using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class GrainFunnelTests
{
    private const string PoolId = "pool-a";

    [Fact]
    public async Task A_capability_call_of_a_proxy_reaches_the_instance_grain_of_its_key_from_a_replica_that_holds_no_binding()
    {
        var grains = new Recording();
        var clients = Substitute.For<IPoolClients>();
        clients.For(PoolId).Returns(new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>()));
        var caller = new GrainPoolCaller(PoolId, clients, new PooledBindings(), new FakeTimeProvider(), _ => grains);
        var instance = Guid.NewGuid();

        var answer = await new GrainFunnel(caller, instance, 7).CallAsync(
            "plugin.input.resync", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty,
            TimeSpan.FromSeconds(5), PoolOwners.Instance(instance), PoolCallClass.Normal, CancellationToken.None);

        answer.Should().NotBeNull();
        var (route, call) = grains.Calls.Should().ContainSingle().Which;
        route.Should().Be(new PoolCallRoute.Instance(instance));
        call.Binding.Should().BeNull();
        call.Target.Should().Be("plugin.input.resync");
        call.Deadline.Should().Be(TimeSpan.FromSeconds(5));
        call.Incarnation.Should().BeNull();
    }

    [Fact]
    public async Task A_call_meant_for_the_incarnation_of_the_proxy_names_it()
    {
        var grains = new Recording();
        var clients = Substitute.For<IPoolClients>();
        clients.For(PoolId).Returns(new PoolClientResult.Connected(Substitute.For<Orleans.IClusterClient>()));
        var caller = new GrainPoolCaller(PoolId, clients, new PooledBindings(), new FakeTimeProvider(), _ => grains);
        var instance = Guid.NewGuid();

        await new GrainFunnel(caller, instance, 7).CallThisIncarnationAsync(
            "plugin.adapter.state", new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolProtocolJson.Default.PoolEmpty,
            TimeSpan.FromSeconds(5), PoolOwners.Instance(instance), CancellationToken.None);

        var (route, call) = grains.Calls.Should().ContainSingle().Which;
        route.Should().Be(new PoolCallRoute.Instance(instance));
        call.Incarnation.Should().Be(7);
        call.Deadline.Should().Be(TimeSpan.FromSeconds(5));
    }

    private sealed class Recording : IPoolGrains
    {
        public Task<CallResult> DescribeAsync(string poolId, TypeDescribe request) => Task.FromResult<CallResult>(new CallResult.NotRunning());

        public Task FeedAsync(Guid instanceId, FeedDelivery delivery) => Task.CompletedTask;

        public List<(PoolCallRoute Route, PoolCall Call)> Calls { get; } = [];

        public Task<CallResult> CallAsync(PoolCallRoute route, PoolCall call, CancellationToken cancellationToken)
        {
            Calls.Add((route, call));
            return Task.FromResult<CallResult>(new CallResult.Ok(Encoding.UTF8.GetBytes("{}")));
        }
    }
}
