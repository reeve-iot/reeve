using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPluginTypesTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private static readonly string FixturePath = PoolFixtureAssemblies.PathOf("PluginForPool");

    private static PooledPluginTypes TypesOver(PooledRig rig, IPluginTypeDescriptorStore store, params string[] listed) => TypesOver(rig, store, new Reeve.Infrastructure.Plugins.PluginsOptions(), listed);

    private static PooledPluginTypes TypesOver(PooledRig rig, IPluginTypeDescriptorStore store, Reeve.Infrastructure.Plugins.PluginsOptions pluginsOptions, string[] listed) =>
        new(store, rig.Replicas, new PoolCalls(() => rig.Replicas), rig.Bindings, rig.Time, Options.Create(new PluginPoolsOptions { Default = { Types = listed } }), PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, Options.Create(pluginsOptions), PooledTestBudgets.Defaults, new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance));

    private static IPoolCaller Throwing(PoolCallException exception)
    {
        var caller = Substitute.For<IPoolCaller>();
        caller.CallAsync(
                LifecycleTargets.Describe,
                Arg.Any<DescribeTypeRequest>(),
                Arg.Any<JsonTypeInfo<DescribeTypeRequest>>(),
                Arg.Any<JsonTypeInfo<PluginTypeDescriptor>>(),
                Arg.Any<PoolCallOptions>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PluginTypeDescriptor>(exception));
        return caller;
    }

    private static IPoolCaller Answering(PluginTypeDescriptor answer)
    {
        var caller = Substitute.For<IPoolCaller>();
        caller.CallAsync(
                LifecycleTargets.Describe,
                Arg.Any<DescribeTypeRequest>(),
                Arg.Any<JsonTypeInfo<DescribeTypeRequest>>(),
                Arg.Any<JsonTypeInfo<PluginTypeDescriptor>>(),
                Arg.Any<PoolCallOptions>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(answer));
        return caller;
    }

    private static PooledPluginTypes TypesOverCaller(IPoolCaller caller, IPluginTypeDescriptorStore? store = null)
    {
        var replicas = Substitute.For<IPoolReplicas>();
        var replica = new PoolReplica(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, caller, CancellationToken.None);
        replicas.WaitForLocalAsync(PoolIds.Default, Arg.Any<CancellationToken>()).Returns(replica);
        replicas.Find(replica.ReplicaId).Returns(replica);
        return new PooledPluginTypes(
            store ?? Substitute.For<IPluginTypeDescriptorStore>(), replicas, new PoolCalls(() => replicas), new PooledBindings(), TimeProvider.System,
            Options.Create(new PluginPoolsOptions()),
            PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, Options.Create(new Reeve.Infrastructure.Plugins.PluginsOptions()), PooledTestBudgets.Defaults, new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance));
    }

    [Fact]
    public async Task A_stored_descriptor_is_used_without_asking_the_pool()
    {
        await using var rig = await PooledRig.StartAsync();
        var hash = await PluginAssemblyShaHasher.ComputeAsync(FixturePath, CancellationToken.None);
        var store = Substitute.For<IPluginTypeDescriptorStore>();
        store.FindAsync(PoolIds.Default, PooledRig.FixtureTypeId, hash, Arg.Any<CancellationToken>()).Returns(rig.Descriptor);

        var factory = await TypesOver(rig, store).ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);

        factory.PluginTypeId.Should().Be(PooledRig.FixtureTypeId);
        factory.DisplayName.Should().Be(rig.Descriptor.Factory!.DisplayName);
        rig.Calls.CountOf(LifecycleTargets.Describe).Should().Be(0);
        await store.DidNotReceiveWithAnyArgs().SaveAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task The_hash_computed_to_find_the_descriptor_reaches_the_grant_of_the_create_request()
    {
        await using var rig = await PooledRig.StartAsync();
        var hash = await PluginAssemblyShaHasher.ComputeAsync(FixturePath, CancellationToken.None);
        var store = Substitute.For<IPluginTypeDescriptorStore>();
        store.FindAsync(PoolIds.Default, PooledRig.FixtureTypeId, hash, Arg.Any<CancellationToken>()).Returns(rig.Descriptor);
        var factory = await TypesOver(rig, store).ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);
        var plugin = factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), PoolHostFakes.Create().Host);

        await plugin.StartAsync(CancellationToken.None);

        var grant = rig.Calls.RequestsTo<CreateInstanceRequest>(LifecycleTargets.Create).Should().ContainSingle().Subject.Grant;
        grant.AssemblySha256.Should().Be(hash);
        grant.AssemblyPath.Should().Be(FixturePath);
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task The_configured_cache_limit_reaches_the_grant_of_the_create_request()
    {
        await using var rig = await PooledRig.StartAsync();
        var hash = await PluginAssemblyShaHasher.ComputeAsync(FixturePath, CancellationToken.None);
        var store = Substitute.For<IPluginTypeDescriptorStore>();
        store.FindAsync(PoolIds.Default, PooledRig.FixtureTypeId, hash, Arg.Any<CancellationToken>()).Returns(rig.Descriptor);
        var factory = await TypesOver(rig, store, new Reeve.Infrastructure.Plugins.PluginsOptions { CacheMaxEntries = 7 }, []).ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);
        var plugin = factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), PoolHostFakes.Create().Host);

        await plugin.StartAsync(CancellationToken.None);

        rig.Calls.RequestsTo<CreateInstanceRequest>(LifecycleTargets.Create).Should().ContainSingle().Subject.Grant.CacheMaxEntries.Should().Be(7);
        await plugin.DisposeAsync();
    }

    [Fact]
    public async Task A_missing_descriptor_is_described_through_the_pool_and_stored()
    {
        await using var rig = await PooledRig.StartAsync();
        var hash = await PluginAssemblyShaHasher.ComputeAsync(FixturePath, CancellationToken.None);
        var store = Substitute.For<IPluginTypeDescriptorStore>();

        var factory = await TypesOver(rig, store).ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);

        rig.Calls.OwnersOf(LifecycleTargets.Describe).Should().Equal((string?)null);
        rig.Calls.UrgencyOf(LifecycleTargets.Describe).Should().Equal(true);
        rig.Calls.CountOf(LifecycleTargets.Describe).Should().Be(1);
        factory.ConfigurationSchema.Select(field => field.Name).Should().Equal("mode", "token");
        await store.Received(1).SaveAsync(
            PoolIds.Default,
            Arg.Is<PluginTypeDescriptor>(saved => saved.PluginTypeId == PooledRig.FixtureTypeId && saved.Factory!.DisplayName == rig.Descriptor.Factory!.DisplayName),
            hash,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_descriptor_without_a_factory_cannot_create_an_instance()
    {
        await using var rig = await PooledRig.StartAsync();
        var hash = await PluginAssemblyShaHasher.ComputeAsync(FixturePath, CancellationToken.None);
        var store = Substitute.For<IPluginTypeDescriptorStore>();
        store.FindAsync(PoolIds.Default, PooledRig.FixtureTypeId, hash, Arg.Any<CancellationToken>()).Returns(rig.Descriptor with { Factory = null });

        var act = () => TypesOver(rig, store).ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);

        var refused = await act.Should().ThrowAsync<PooledPluginCallException>();
        refused.Which.Code.Should().Be(PluginCallCodes.TypeNotFound);
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task Parts_are_read_from_the_store_and_described_once_per_hash()
    {
        await using var rig = await PooledRig.StartAsync();
        var hash = await PluginAssemblyShaHasher.ComputeAsync(FixturePath, CancellationToken.None);
        PluginTypeDescriptor? saved = null;
        var store = Substitute.For<IPluginTypeDescriptorStore>();
        store.FindAsync(PoolIds.Default, PooledRig.FixtureTypeId, hash, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(saved));
        store.SaveAsync(PoolIds.Default, Arg.Any<PluginTypeDescriptor>(), hash, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                saved = call.Arg<PluginTypeDescriptor>();
                return Task.CompletedTask;
            });
        var types = TypesOver(rig, store);

        var first = await types.ResolvePartsAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);
        var second = await types.ResolvePartsAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);
        await types.ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);

        rig.Calls.CountOf(LifecycleTargets.Describe).Should().Be(1);
        first.Blocks.Select(block => block.BlockTypeId).Should().Contain("pool-fixture.echo");
        second.Should().BeEquivalentTo(first, options => options.ComparingRecordsByMembers());
    }

    [Fact]
    public async Task A_describe_answer_for_another_type_is_refused_and_nothing_is_stored()
    {
        await using var rig = await PooledRig.StartAsync();
        var store = Substitute.For<IPluginTypeDescriptorStore>();
        var caller = Answering(rig.Descriptor with { PluginTypeId = "another.type" });
        var types = TypesOverCaller(caller, store);

        var act = () => types.ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);

        var refused = await act.Should().ThrowAsync<PooledPluginCallException>();
        refused.Which.Message.Should().Contain(PooledRig.FixtureTypeId).And.Contain("another.type");
        await store.DidNotReceiveWithAnyArgs().SaveAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task An_assembly_that_cannot_be_read_is_refused_as_not_loadable_and_stores_nothing()
    {
        await using var rig = await PooledRig.StartAsync();
        var store = Substitute.For<IPluginTypeDescriptorStore>();
        var missing = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.dll");

        var act = () => TypesOver(rig, store).ResolveAsync(PooledRig.FixtureTypeId, missing, CancellationToken.None);

        (await act.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
        await store.DidNotReceiveWithAnyArgs().SaveAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task A_file_the_pool_cannot_load_surfaces_the_pool_refusal_and_stores_nothing()
    {
        await using var rig = await PooledRig.StartAsync();
        var store = Substitute.For<IPluginTypeDescriptorStore>();
        var notAssembly = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.dll");
        await File.WriteAllTextAsync(notAssembly, "not an assembly");
        try
        {
            var act = () => TypesOver(rig, store).ResolveAsync(PooledRig.FixtureTypeId, notAssembly, CancellationToken.None);

            (await act.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.AssemblyNotLoadable);
            rig.Calls.CountOf(LifecycleTargets.Describe).Should().Be(1);
            await store.DidNotReceiveWithAnyArgs().SaveAsync(default!, default!, default!, default);
        }
        finally
        {
            File.Delete(notAssembly);
        }
    }

    [Fact]
    public async Task The_resolved_factory_creates_a_pooled_plugin()
    {
        await using var rig = await PooledRig.StartAsync();
        var store = Substitute.For<IPluginTypeDescriptorStore>();

        var factory = await TypesOver(rig, store).ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);
        var plugin = factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), Substitute.For<IPluginHostServices>());

        plugin.Should().BeOfType<PooledPlugin>();
    }

    [Fact]
    public async Task No_type_runs_in_the_pool_unless_it_is_listed()
    {
        await using var rig = await PooledRig.StartAsync();

        TypesOver(rig, Substitute.For<IPluginTypeDescriptorStore>()).RunsInPool(PooledRig.FixtureTypeId).Should().BeFalse();
        TypesOver(rig, Substitute.For<IPluginTypeDescriptorStore>(), "other").RunsInPool(PooledRig.FixtureTypeId).Should().BeFalse();
    }

    [Theory]
    [InlineData("pool-fixture")]
    [InlineData("POOL-Fixture")]
    public async Task A_listed_type_runs_in_the_pool_ignoring_case(string listed)
    {
        await using var rig = await PooledRig.StartAsync();

        var types = TypesOver(rig, Substitute.For<IPluginTypeDescriptorStore>(), listed);

        types.RunsInPool(PooledRig.FixtureTypeId).Should().BeTrue();
        types.RunsInPool("Pool-Fixture").Should().BeTrue();
    }

    [Fact]
    public async Task A_resolve_fails_with_pool_not_running_when_no_replica_appears_within_the_describe_budget()
    {
        await using var rig = await PooledRig.StartAsync();
        var clock = new FakeTimeProvider();
        var replicas = new LateReplicas(rig.Replicas);
        var types = new PooledPluginTypes(
            Substitute.For<IPluginTypeDescriptorStore>(), replicas, new PoolCalls(() => replicas), rig.Bindings, clock,
            Options.Create(new PluginPoolsOptions()),
            PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, Options.Create(new Reeve.Infrastructure.Plugins.PluginsOptions()), PooledTestBudgets.Defaults, new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance));

        var resolve = types.ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);
        await replicas.Asked.WaitAsync(TimeSpan.FromSeconds(60));
        resolve.IsCompleted.Should().BeFalse();
        clock.Advance(PooledPluginTypes.DescribeBudget);

        var act = async () => await resolve.WaitAsync(TimeSpan.FromSeconds(60));
        var failure = (await act.Should().ThrowAsync<PooledPluginCallException>()).Which;
        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        rig.Calls.CountOf(LifecycleTargets.Describe).Should().Be(0);
    }

    [Fact]
    public async Task A_resolve_fails_with_pool_not_running_when_the_replica_was_lost()
    {
        await using var rig = await PooledRig.StartAsync();
        var types = TypesOver(rig, Substitute.For<IPluginTypeDescriptorStore>());
        await rig.LoseReplica();

        var act = () => types.ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);

        (await act.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.PoolNotRunning);
    }

    [Fact]
    public async Task A_resolve_fails_with_pool_not_running_when_the_replica_is_lost_during_the_describe()
    {
        var types = TypesOverCaller(Throwing(new PoolCallException(PoolCallCodes.SessionEnded, "The session has ended.")));

        var act = () => types.ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);

        (await act.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.PoolNotRunning);
    }

    [Fact]
    public async Task A_resolve_fails_with_pool_not_running_when_the_describe_misses_its_deadline()
    {
        var types = TypesOverCaller(Throwing(new PoolCallException(PoolCallCodes.DeadlineExceeded, "The call exceeded its deadline.")));

        var act = () => types.ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);

        (await act.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PluginCallCodes.PoolNotRunning);
    }

    [Fact]
    public async Task A_replica_that_appears_within_the_budget_is_described()
    {
        await using var rig = await PooledRig.StartAsync();
        var clock = new FakeTimeProvider();
        var replicas = new LateReplicas(rig.Replicas);
        var types = new PooledPluginTypes(
            Substitute.For<IPluginTypeDescriptorStore>(), replicas, new PoolCalls(() => replicas), rig.Bindings, clock,
            Options.Create(new PluginPoolsOptions()),
            PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, Options.Create(new Reeve.Infrastructure.Plugins.PluginsOptions()), PooledTestBudgets.Defaults, new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance));

        var resolve = types.ResolveAsync(PooledRig.FixtureTypeId, FixturePath, CancellationToken.None);
        await replicas.Asked.WaitAsync(TimeSpan.FromSeconds(60));
        clock.Advance(PooledPluginTypes.DescribeBudget - TimeSpan.FromSeconds(1));
        replicas.Appear();

        var factory = await resolve.WaitAsync(HangGuard);

        factory.PluginTypeId.Should().Be(PooledRig.FixtureTypeId);
        rig.Calls.CountOf(LifecycleTargets.Describe).Should().Be(1);
    }
}
