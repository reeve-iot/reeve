using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRegistryRegistrationTests
{
    private static PluginRegistry EmptyRegistry() =>
        new(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]));

    private sealed class NativeFactory(string id) : IPluginFactory
    {
        public string PluginTypeId { get; } = id;
        public string DisplayName => PluginTypeId;
        public string Description => string.Empty;
        public PluginCategory Category => PluginCategory.Output;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void Register_adds_a_new_factory_and_Find_returns_it()
    {
        var registry = EmptyRegistry();
        var factory = new NativeFactory("acme.sink");

        registry.Register(factory, null);

        registry.IsLoaded("acme.sink").Should().BeTrue();
        registry.Find("acme.sink").Should().BeSameAs(factory);
    }

    [Fact]
    public void Register_replaces_an_incumbent_factory_with_the_same_id()
    {
        var registry = EmptyRegistry();
        var v1 = new NativeFactory("acme.sink");
        var v2 = new NativeFactory("acme.sink");
        registry.Register(v1, null);

        registry.Register(v2, null);

        registry.Find("acme.sink").Should().BeSameAs(v2);
    }

    [Fact]
    public void Register_replaces_an_incumbent_native_factory_on_update()
    {
        var registry = EmptyRegistry();
        var v1 = new NativeFactory("acme.adapter");
        var v2 = new NativeFactory("acme.adapter");
        registry.Register(v1, null);

        registry.Register(v2, null);

        registry.Find("acme.adapter").Should().BeSameAs(v2);
    }

    [Fact]
    public void Register_adds_a_brand_new_id()
    {
        var registry = EmptyRegistry();
        var factory = new NativeFactory("brand.new");

        registry.Register(factory, null);

        registry.IsLoaded("brand.new").Should().BeTrue();
        registry.GetAll().Should().ContainSingle().Which.Should().BeSameAs(factory);
    }

    [Fact]
    public void Unregister_removes_a_registered_factory()
    {
        var registry = EmptyRegistry();
        registry.Register(new NativeFactory("acme.sink"), null);

        registry.Unregister("acme.sink").Should().BeTrue();

        registry.IsLoaded("acme.sink").Should().BeFalse();
        registry.Unregister("acme.sink").Should().BeFalse("removing an absent id is a no-op");
    }

    [Fact]
    public void Constructor_seeds_the_instanceless_set_and_IsInstanceless_reads_it()
    {
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(),
            new DiscoveryMatcherIndex([]), instancelessPluginTypeIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "acme.block" });

        registry.IsInstanceless("acme.block").Should().BeTrue();
        registry.IsInstanceless("ACME.BLOCK").Should().BeTrue("ids are compared OrdinalIgnoreCase");
        registry.IsInstanceless("other").Should().BeFalse();
    }

    [Fact]
    public void MarkInstanceless_then_ClearInstanceless_toggles_IsInstanceless()
    {
        var registry = EmptyRegistry();
        registry.IsInstanceless("acme.trigger").Should().BeFalse();

        registry.MarkInstanceless("acme.trigger");
        registry.IsInstanceless("acme.trigger").Should().BeTrue();

        registry.ClearInstanceless("acme.trigger");
        registry.IsInstanceless("acme.trigger").Should().BeFalse();
    }

    [Fact]
    public async Task Register_and_Find_are_safe_under_concurrent_access()
    {
        var registry = EmptyRegistry();
        const int writers = 8;
        const int perWriter = 250;

        var writeTasks = Enumerable.Range(0, writers).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < perWriter; i++)
            {
                registry.Register(new NativeFactory($"plugin.{w}.{i}"), null);
            }
        }));

        var readTask = Task.Run(() =>
        {
            for (var i = 0; i < writers * perWriter; i++)
            {
                _ = registry.GetAll().Count;
                _ = registry.Find($"plugin.0.{i % perWriter}");
            }
        });

        await Task.WhenAll(writeTasks.Append(readTask));

        registry.GetAll().Should().HaveCount(writers * perWriter);
        registry.Find("plugin.7.249").Should().NotBeNull();
    }

    [Fact]
    public void Find_and_GetAll_read_the_factories_seeded_through_the_constructor()
    {
        var seed = new NativeFactory("seeded.sink");
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["seeded.sink"] = seed },
            new DiscoveryMatcherIndex([]),
            instancelessPluginTypeIds: null);

        registry.Find("seeded.sink").Should().BeSameAs(seed);
        registry.GetAll().Should().ContainSingle().Which.Should().BeSameAs(seed);
        registry.IsInstanceless("seeded.sink").Should().BeFalse("a null instanceless set means no ids are instanceless");
    }

    [Fact]
    public void Boot_seed_stays_behaviour_identical_after_the_concurrent_backing_swap()
    {
        var sinkA = new NativeFactory("seeded.a");
        var sinkB = new NativeFactory("seeded.b");
        var matchers = new DiscoveryMatcherIndex([]);

        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
            {
                ["seeded.a"] = sinkA,
                ["seeded.b"] = sinkB,
            },
            matchers, instancelessPluginTypeIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "seeded.b" });

        registry.GetAll().Should().HaveCount(2).And.Contain(new IPluginFactory[] { sinkA, sinkB });
        registry.Find("seeded.a").Should().BeSameAs(sinkA);
        registry.Find("SEEDED.B").Should().BeSameAs(sinkB, "ids are matched OrdinalIgnoreCase as at boot");
        registry.IsLoaded("seeded.a").Should().BeTrue();

        registry.IsInstanceless("seeded.b").Should().BeTrue();
        registry.IsInstanceless("seeded.a").Should().BeFalse();

        registry.MatcherIndex.Should().BeSameAs(matchers);
    }
}
