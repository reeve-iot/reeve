using System.Collections.Frozen;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Cluster.Generations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class GenerationInstanceFactsTests
{
    private const string TypeId = "fixture.plugin";

    private readonly Guid instance = Guid.NewGuid();
    private readonly FakeGenerationStore store = new();
    private readonly GenerationInstanceFacts facts;

    public GenerationInstanceFactsTests() => facts = new GenerationInstanceFacts(store, Substitute.For<IServiceScopeFactory>());

    private static PluginTypeEntry Entry => new(TypeId, Guid.Empty, "1.0.0", "sha", null);

    private PluginInstanceState Instances(long revision) => PluginInstanceState.Build([(instance, TypeId, true, revision)], null);

    private void PublishAll() => store.Publish(
        (PluginInstanceConvergence.AggregateType, Instances(3)),
        (PluginTypeCatchUp.AggregateType, new PluginTypeState(new Dictionary<string, PluginTypeEntry> { [TypeId] = Entry }.ToFrozenDictionary())),
        (PluginPoolAssignmentState.AggregateType, new PluginPoolAssignmentState(new Dictionary<string, string> { [TypeId] = "pool-a" }.ToFrozenDictionary())),
        (PluginGrantConvergence.AggregateType, PluginGrantState.Build([], null)));

    [Fact]
    public void An_instance_is_described_by_the_current_generation_and_is_unknown_before_the_first_one()
    {
        var before = facts.Current(instance).Facts;

        PublishAll();

        before.Should().BeNull();
        facts.Current(instance).Facts.Should().Be(new InstanceRowFacts(TypeId, true, 3, Entry, "pool-a", PluginGrantTypeState.None));
        facts.Current(instance).BuiltOn.Should().BeSameAs(store.Current);
        facts.Current(Guid.NewGuid()).Facts.Should().BeNull();
    }

    [Fact]
    public void A_generation_that_changes_no_instance_type_or_assignment_announces_nothing()
    {
        var announced = 0;
        facts.Changed += () => announced++;
        PublishAll();
        ((IGenerationView)facts).Observe(store.Current!);

        store.Publish((PluginGrantConvergence.AggregateType, PluginGrantState.Build([], null)));
        ((IGenerationView)facts).Observe(store.Current!);
        var unchanged = announced;
        store.Publish((PluginInstanceConvergence.AggregateType, Instances(4)));
        ((IGenerationView)facts).Observe(store.Current!);

        unchanged.Should().Be(1);
        announced.Should().Be(2);
    }
}
