using AwesomeAssertions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Plugins.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster.Generations;

public sealed class PluginConfigViewTests
{
    private readonly FakeGenerationStore store = new();
    private readonly PluginConfigView view;
    private int raised;

    public PluginConfigViewTests()
    {
        view = new PluginConfigView(store);
        view.Changed += () => raised++;
    }

    [Fact]
    public void Nothing_is_served_before_the_first_load()
    {
        view.TryGet().Should().BeNull();
        ((IConfigView<PluginConfig>)view).Invoking(config => config.Current).Should().Throw<ConfigurationNotLoadedException>();
    }

    [Fact]
    public void One_object_holds_the_parts_of_one_generation_and_stays_while_they_stay()
    {
        var pools = PluginPoolState.Build([], null);
        Publish(pools);
        var first = view.TryGet()!;
        first.Pools.Should().BeSameAs(pools);
        first.Number.Should().Be(store.Current!.Head);

        store.Publish(("device", new object()));

        view.TryGet().Should().BeSameAs(first);
        Observe();
        raised.Should().Be(1);
    }

    [Fact]
    public void A_new_part_gives_a_new_object_with_a_higher_number()
    {
        Publish(PluginPoolState.Build([], null));
        var first = view.TryGet()!;
        Observe();

        var instances = PluginInstanceState.Build([(Guid.NewGuid(), "type", true, 1)], null);
        store.Publish((PluginInstanceConvergence.AggregateType, instances));

        var second = view.TryGet()!;
        second.Instances.Should().BeSameAs(instances);
        second.Pools.Should().BeSameAs(first.Pools);
        second.Number.Should().BeGreaterThan(first.Number);
        Observe();
        raised.Should().Be(2);
    }

    private void Observe() => ((IGenerationView)view).Observe(store.Current!);

    private void Publish(PluginPoolState pools) => store.Publish(
        (PluginInstanceConvergence.AggregateType, PluginInstanceState.Build([], null)),
        (PluginPoolAssignmentState.AggregateType, PluginPoolAssignmentState.Build([], null)),
        (PluginTypeCatchUp.AggregateType, PluginTypeState.Build([], [], null)),
        (PluginGrantConvergence.AggregateType, PluginGrantState.Build([], null)),
        (PluginPoolState.AggregateType, pools));
}
