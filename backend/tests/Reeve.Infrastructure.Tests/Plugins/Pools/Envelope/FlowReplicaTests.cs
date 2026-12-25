using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class FlowReplicaTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);

    [Fact]
    public async Task Every_scope_of_one_flow_opens_on_the_same_replica()
    {
        var (first, second) = (new RecordingScopeHost(), new RecordingScopeHost());
        await using var cluster = await EnvelopeCluster.StartAsync(_ => { }, _ => { }, scopes: first);
        await cluster.JoinSiloAsync(second);
        var grains = new ClusterClientScopeGrains(await cluster.ClientAsync());
        var flows = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToList();

        foreach (var flow in flows)
        {
            foreach (var type in new[] { "fixture.one", "fixture.two", "fixture.three" })
            {
                var open = new ScopeOpen(Guid.NewGuid(), ScopeKind.Flow, "replica-a", flow.ToByteArray(), flow, false);
                (await grains.OpenAsync(ScopeKeys.Of(type, flow), open).WaitAsync(Guard)).Should().BeOfType<CallResult.Ok>();
            }
        }

        var onFirst = FlowsOf(first);
        var onSecond = FlowsOf(second);
        onFirst.Should().NotIntersectWith(onSecond);
        onFirst.Concat(onSecond).Should().BeEquivalentTo(flows);
    }

    private static List<Guid> FlowsOf(RecordingScopeHost host) =>
        [.. host.Opened.Select(open => new Guid(open.Opening)).Distinct()];
}
