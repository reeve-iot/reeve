using System.Collections.Frozen;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class GenerationInstanceFactsTests
{
    private const string TypeId = "fixture.plugin";

    private readonly Guid instance = Guid.NewGuid();
    private readonly FakePluginConfigView view = new();
    private readonly GenerationInstanceFacts facts;

    public GenerationInstanceFactsTests() => facts = new GenerationInstanceFacts(view, Substitute.For<IServiceScopeFactory>());

    private static PluginTypeEntry Entry => new(TypeId, Guid.Empty, "1.0.0", "sha", SignatureStatus.Verified);

    private PluginConfig PublishAll() => view.Publish(
        PluginInstanceState.Build([(instance, TypeId, true, 3, TypeId)], null),
        new PluginPoolAssignmentState(new Dictionary<string, string> { [TypeId] = "pool-a" }.ToFrozenDictionary()),
        new PluginTypeState(new Dictionary<string, PluginTypeEntry> { [TypeId] = Entry }.ToFrozenDictionary()));

    [Fact]
    public void An_instance_is_described_by_the_current_configuration_and_is_unknown_before_the_first_one()
    {
        var before = facts.Current(instance).Facts;

        var published = PublishAll();

        before.Should().BeNull();
        facts.Current(instance).Facts.Should().Be(new InstanceRowFacts(TypeId, true, 3, Entry, "pool-a", PluginGrantTypeState.None));
        facts.Current(instance).BuiltOn.Should().BeSameAs(published);
        facts.Current(Guid.NewGuid()).Facts.Should().BeNull();
    }

    [Fact]
    public void A_new_configuration_is_announced()
    {
        var announced = 0;
        facts.Changed += () => announced++;

        PublishAll();

        announced.Should().Be(1);
    }
}
