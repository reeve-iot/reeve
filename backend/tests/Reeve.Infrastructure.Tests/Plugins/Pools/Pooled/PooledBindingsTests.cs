using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledBindingsTests
{
    [Fact]
    public void An_unbind_removes_only_the_binding_it_names()
    {
        var instances = new PooledBindings();
        var replica = PoolReplicaId.New();
        var id = Guid.NewGuid();
        var older = new PooledBinding(id, replica, Substitute.For<IPluginHostServices>());
        var newer = new PooledBinding(id, replica, Substitute.For<IPluginHostServices>());
        instances.Bind(older);
        instances.Bind(newer);

        instances.Unbind(older);

        instances.Find(id, replica).Should().BeSameAs(newer);
        instances.Unbind(newer);
        instances.Find(id, replica).Should().BeNull();
    }

    [Fact]
    public void A_binding_of_a_bound_id_replaces_the_earlier_binding()
    {
        var instances = new PooledBindings();
        var id = Guid.NewGuid();
        var first = PoolReplicaId.New();
        var second = PoolReplicaId.New();
        instances.Bind(new PooledBinding(id, first, Substitute.For<IPluginHostServices>()));

        instances.Bind(new PooledBinding(id, second, Substitute.For<IPluginHostServices>()));

        instances.Find(id, first).Should().BeNull();
        instances.Find(id, second).Should().NotBeNull();
        instances.InstancesBoundTo(first).Should().BeEmpty();
        instances.InstancesBoundTo(second).Should().Equal(id);
    }

    [Fact]
    public void Unbinding_runs_every_cleanup_once_with_the_binding()
    {
        var order = new List<string>();
        var first = new RecordingCleanup("first", order);
        var second = new RecordingCleanup("second", order);
        var instances = new PooledBindings([first, second], new RecordingLogger<PooledBindings>());
        var binding = new PooledBinding(Guid.NewGuid(), PoolReplicaId.New(), Substitute.For<IPluginHostServices>());
        instances.Bind(binding);

        instances.Unbind(binding);
        instances.Unbind(binding);

        first.Calls.Should().ContainSingle().Which.Should().BeSameAs(binding);
        second.Calls.Should().ContainSingle().Which.Should().BeSameAs(binding);
        order.Should().Equal("first", "second");
    }

    [Fact]
    public void Unbinding_a_binding_that_is_no_longer_the_bound_one_runs_nothing()
    {
        var cleanup = new RecordingCleanup();
        var instances = new PooledBindings([cleanup], new RecordingLogger<PooledBindings>());
        var id = Guid.NewGuid();
        var replica = PoolReplicaId.New();
        var older = new PooledBinding(id, replica, Substitute.For<IPluginHostServices>());
        var newer = new PooledBinding(id, replica, Substitute.For<IPluginHostServices>());
        instances.Bind(older);
        instances.Bind(newer);
        cleanup.Calls.Should().ContainSingle().Which.Should().BeSameAs(older);

        instances.Unbind(older);
        instances.Unbind(new PooledBinding(Guid.NewGuid(), replica, Substitute.For<IPluginHostServices>()));

        cleanup.Calls.Should().ContainSingle().Which.Should().BeSameAs(older);
        instances.Find(id, replica).Should().BeSameAs(newer);
    }

    [Fact]
    public void Binding_over_another_binding_of_the_instance_cleans_up_the_replaced_one()
    {
        var cleanup = new RecordingCleanup();
        var instances = new PooledBindings([cleanup], new RecordingLogger<PooledBindings>());
        var id = Guid.NewGuid();
        var first = new PooledBinding(id, PoolReplicaId.New(), Substitute.For<IPluginHostServices>());
        var second = new PooledBinding(id, PoolReplicaId.New(), Substitute.For<IPluginHostServices>());
        instances.Bind(first);
        cleanup.Calls.Should().BeEmpty();

        instances.Bind(second);

        cleanup.Calls.Should().ContainSingle().Which.Should().BeSameAs(first);
        instances.Unbind(second);
        cleanup.Calls.Should().HaveCount(2);
        cleanup.Calls[1].Should().BeSameAs(second);
    }

    [Fact]
    public void A_cleanup_that_throws_does_not_stop_the_others()
    {
        var order = new List<string>();
        var failing = new RecordingCleanup("failing", order, throws: true);
        var after = new RecordingCleanup("after", order);
        var logger = new RecordingLogger<PooledBindings>();
        var instances = new PooledBindings([failing, after], logger);
        var binding = new PooledBinding(Guid.NewGuid(), PoolReplicaId.New(), Substitute.For<IPluginHostServices>());
        instances.Bind(binding);

        instances.Unbind(binding);

        order.Should().Equal("failing", "after");
        var entry = logger.Logged.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Error);
        entry.Message.Should().Contain(binding.SubjectId.ToString());
        entry.Exception.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("cleanup failed for failing");
    }

    [Fact]
    public void Unbinding_a_replica_unbinds_every_instance_of_it_once_and_leaves_the_others()
    {
        var cleanup = new RecordingCleanup();
        var instances = new PooledBindings([cleanup], new RecordingLogger<PooledBindings>());
        var lost = PoolReplicaId.New();
        var kept = PoolReplicaId.New();
        var host = Substitute.For<IPluginHostServices>();
        var onLost = Enumerable.Range(0, 3).Select(_ => new PooledBinding(Guid.NewGuid(), lost, host)).ToList();
        var elsewhere = new PooledBinding(Guid.NewGuid(), kept, host);
        foreach (var binding in onLost.Append(elsewhere))
        {
            instances.Bind(binding);
        }

        var unbound = instances.UnbindReplica(lost);
        var again = instances.UnbindReplica(lost);

        unbound.Should().BeEquivalentTo(onLost.Select(binding => binding.SubjectId));
        again.Should().BeEmpty();
        cleanup.Calls.Should().BeEquivalentTo(onLost);
        instances.Find(elsewhere.SubjectId, kept).Should().BeSameAs(elsewhere);
        instances.InstancesBoundTo(lost).Should().BeEmpty();
    }

    [Fact]
    public void The_registration_resolves_the_instances_with_the_registered_cleanups()
    {
        var cleanup = new RecordingCleanup();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IPooledBindingCleanup>(cleanup);
        services.AddPooledInstances();
        using var provider = services.BuildServiceProvider();
        var binding = new PooledBinding(Guid.NewGuid(), PoolReplicaId.New(), Substitute.For<IPluginHostServices>());

        var instances = provider.GetRequiredService<PooledBindings>();
        instances.Bind(binding);
        instances.Unbind(binding);

        cleanup.Calls.Should().ContainSingle().Which.Should().BeSameAs(binding);
    }
}
