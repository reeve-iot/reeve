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
        var older = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, replica, Substitute.For<IPluginHostServices>());
        var newer = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, replica, Substitute.For<IPluginHostServices>());
        instances.Bind(older);
        instances.Bind(newer);

        instances.Unbind(older);

        instances.FindInstance(id, replica).Should().BeSameAs(newer);
        instances.Unbind(newer);
        instances.FindInstance(id, replica).Should().BeNull();
    }

    [Fact]
    public void A_binding_of_a_bound_id_replaces_the_earlier_binding()
    {
        var instances = new PooledBindings();
        var id = Guid.NewGuid();
        var first = PoolReplicaId.New();
        var second = PoolReplicaId.New();
        instances.Bind(new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, first, Substitute.For<IPluginHostServices>()));

        instances.Bind(new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, second, Substitute.For<IPluginHostServices>()));

        instances.FindInstance(id, first).Should().BeNull();
        instances.FindInstance(id, second).Should().NotBeNull();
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
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), PoolReplicaId.New(), Substitute.For<IPluginHostServices>());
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
        var older = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, replica, Substitute.For<IPluginHostServices>());
        var newer = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, replica, Substitute.For<IPluginHostServices>());
        instances.Bind(older);
        instances.Bind(newer);
        cleanup.Calls.Should().ContainSingle().Which.Should().BeSameAs(older);

        instances.Unbind(older);
        instances.Unbind(new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), replica, Substitute.For<IPluginHostServices>()));

        cleanup.Calls.Should().ContainSingle().Which.Should().BeSameAs(older);
        instances.FindInstance(id, replica).Should().BeSameAs(newer);
    }

    [Fact]
    public void Binding_over_another_binding_of_the_instance_cleans_up_the_replaced_one()
    {
        var cleanup = new RecordingCleanup();
        var instances = new PooledBindings([cleanup], new RecordingLogger<PooledBindings>());
        var id = Guid.NewGuid();
        var first = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, PoolReplicaId.New(), Substitute.For<IPluginHostServices>());
        var second = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", id, PoolReplicaId.New(), Substitute.For<IPluginHostServices>());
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
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), PoolReplicaId.New(), Substitute.For<IPluginHostServices>());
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
        var onLost = Enumerable.Range(0, 3).Select(_ => new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), lost, host)).ToList();
        var elsewhere = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), kept, host);
        foreach (var binding in onLost.Append(elsewhere))
        {
            instances.Bind(binding);
        }

        var unbound = instances.UnbindReplica(lost);
        var again = instances.UnbindReplica(lost);

        unbound.Should().BeEquivalentTo(onLost.Select(binding => binding.SubjectId));
        again.Should().BeEmpty();
        cleanup.Calls.Should().BeEquivalentTo(onLost);
        instances.FindInstance(elsewhere.SubjectId, kept).Should().BeSameAs(elsewhere);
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
        var binding = new PooledBinding(PooledBindingKind.Instance, "fixture.plugin", Guid.NewGuid(), PoolReplicaId.New(), Substitute.For<IPluginHostServices>());

        var instances = provider.GetRequiredService<PooledBindings>();
        instances.Bind(binding);
        instances.Unbind(binding);

        cleanup.Calls.Should().ContainSingle().Which.Should().BeSameAs(binding);
    }

    [Fact]
    public void Two_bindings_of_one_subject_are_found_by_their_own_ids()
    {
        var bindings = new PooledBindings();
        var replica = PoolReplicaId.New();
        var subject = Guid.NewGuid();
        var instance = Make(PooledBindingKind.Instance, subject, replica);
        var type = Make(PooledBindingKind.Type, subject, replica);
        bindings.Bind(instance);
        bindings.Bind(type);

        bindings.Find(instance.BindingId, replica).Should().BeSameAs(instance);
        bindings.Find(type.BindingId, replica).Should().BeSameAs(type);
        bindings.Find(instance.BindingId, PoolReplicaId.New()).Should().BeNull();
        bindings.FindInstance(subject, replica).Should().BeSameAs(instance);
        bindings.InstancesBoundTo(replica).Should().Equal(subject);
    }

    [Fact]
    public void Binding_an_instance_again_ends_the_previous_copy_and_no_type_binding()
    {
        var cleanup = new RecordingCleanup();
        var bindings = new PooledBindings([cleanup], new RecordingLogger<PooledBindings>());
        var replica = PoolReplicaId.New();
        var subject = Guid.NewGuid();
        var first = Make(PooledBindingKind.Instance, subject, replica);
        var type = Make(PooledBindingKind.Type, subject, replica);
        var second = Make(PooledBindingKind.Instance, subject, replica);
        bindings.Bind(first);
        bindings.Bind(type);

        bindings.Bind(second);

        first.Ended.IsCancellationRequested.Should().BeTrue();
        type.Ended.IsCancellationRequested.Should().BeFalse();
        second.Ended.IsCancellationRequested.Should().BeFalse();
        cleanup.Calls.Should().ContainSingle().Which.Should().BeSameAs(first);
        bindings.Find(type.BindingId, replica).Should().BeSameAs(type);
        bindings.Find(first.BindingId, replica).Should().BeNull();
        bindings.FindInstance(subject, replica).Should().BeSameAs(second);
    }

    [Fact]
    public void Binding_a_type_never_replaces_anything()
    {
        var cleanup = new RecordingCleanup();
        var bindings = new PooledBindings([cleanup], new RecordingLogger<PooledBindings>());
        var replica = PoolReplicaId.New();
        var subject = Guid.NewGuid();
        var firstType = Make(PooledBindingKind.Type, subject, replica);
        var secondType = Make(PooledBindingKind.Type, subject, replica);
        var instance = Make(PooledBindingKind.Instance, subject, replica);
        bindings.Bind(instance);
        bindings.Bind(firstType);

        bindings.Bind(secondType);

        cleanup.Calls.Should().BeEmpty();
        bindings.Find(firstType.BindingId, replica).Should().BeSameAs(firstType);
        bindings.Find(secondType.BindingId, replica).Should().BeSameAs(secondType);
        bindings.FindInstance(subject, replica).Should().BeSameAs(instance);
    }

    [Fact]
    public void The_ended_token_is_cancelled_by_unbind_and_by_replica_loss()
    {
        var bindings = new PooledBindings();
        var lost = PoolReplicaId.New();
        var kept = PoolReplicaId.New();
        var unbound = Make(PooledBindingKind.Type, Guid.NewGuid(), kept);
        var instanceOnLost = Make(PooledBindingKind.Instance, Guid.NewGuid(), lost);
        var typeOnLost = Make(PooledBindingKind.Type, Guid.NewGuid(), lost);
        var survivor = Make(PooledBindingKind.Instance, Guid.NewGuid(), kept);
        foreach (var binding in new[] { unbound, instanceOnLost, typeOnLost, survivor })
        {
            bindings.Bind(binding);
        }

        bindings.Unbind(unbound);
        bindings.UnbindReplica(lost);

        unbound.Ended.IsCancellationRequested.Should().BeTrue();
        instanceOnLost.Ended.IsCancellationRequested.Should().BeTrue();
        typeOnLost.Ended.IsCancellationRequested.Should().BeTrue();
        survivor.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void The_ended_token_is_cancelled_before_the_cleanups_run()
    {
        var seen = new List<bool>();
        var binding = Make(PooledBindingKind.Type, Guid.NewGuid(), PoolReplicaId.New());
        var bindings = new PooledBindings([new EndedObserver(seen)], new RecordingLogger<PooledBindings>());
        bindings.Bind(binding);

        bindings.Unbind(binding);

        seen.Should().Equal(true);
    }

    [Fact]
    public void Each_cleanup_runs_once_per_binding_of_either_kind()
    {
        var cleanup = new RecordingCleanup();
        var bindings = new PooledBindings([cleanup], new RecordingLogger<PooledBindings>());
        var replica = PoolReplicaId.New();
        var instance = Make(PooledBindingKind.Instance, Guid.NewGuid(), replica);
        var type = Make(PooledBindingKind.Type, Guid.NewGuid(), replica);
        bindings.Bind(instance);
        bindings.Bind(type);

        bindings.Unbind(type);
        bindings.Unbind(type);
        bindings.UnbindReplica(replica);
        bindings.UnbindReplica(replica);
        bindings.Unbind(instance);

        cleanup.Calls.Should().HaveCount(2);
        cleanup.Calls.Should().Contain([instance, type]);
    }

    [Fact]
    public void Unbinding_a_replica_returns_the_subjects_of_its_instance_bindings_only()
    {
        var bindings = new PooledBindings();
        var replica = PoolReplicaId.New();
        var instance = Make(PooledBindingKind.Instance, Guid.NewGuid(), replica);
        bindings.Bind(instance);
        bindings.Bind(Make(PooledBindingKind.Type, Guid.NewGuid(), replica));
        bindings.Bind(Make(PooledBindingKind.Type, instance.SubjectId, replica));

        bindings.UnbindReplica(replica).Should().Equal(instance.SubjectId);
    }

    [Fact]
    public void A_throwing_ended_callback_stops_no_other_binding_of_a_lost_replica()
    {
        var cleanup = new RecordingCleanup();
        var logger = new RecordingLogger<PooledBindings>();
        var bindings = new PooledBindings([cleanup], logger);
        var replica = PoolReplicaId.New();
        var instance = Make(PooledBindingKind.Instance, Guid.NewGuid(), replica);
        var type = Make(PooledBindingKind.Type, Guid.NewGuid(), replica);
        bindings.Bind(instance);
        bindings.Bind(type);
        using var registration = type.Ended.Register(() => throw new InvalidOperationException("ended callback failed"));

        var unbound = bindings.UnbindReplica(replica);

        unbound.Should().Equal(instance.SubjectId);
        instance.Ended.IsCancellationRequested.Should().BeTrue();
        type.Ended.IsCancellationRequested.Should().BeTrue();
        cleanup.Calls.Should().BeEquivalentTo([instance, type]);
        logger.Logged.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Error);
    }

    [Fact]
    public void Binding_over_a_copy_whose_ended_callback_throws_binds_the_new_copy_and_cleans_up_the_old_one()
    {
        var cleanup = new RecordingCleanup();
        var bindings = new PooledBindings([cleanup], new RecordingLogger<PooledBindings>());
        var replica = PoolReplicaId.New();
        var subject = Guid.NewGuid();
        var older = Make(PooledBindingKind.Instance, subject, replica);
        var newer = Make(PooledBindingKind.Instance, subject, replica);
        bindings.Bind(older);
        using var registration = older.Ended.Register(() => throw new InvalidOperationException("ended callback failed"));

        var bind = () => bindings.Bind(newer);

        bind.Should().NotThrow();
        bindings.FindInstance(subject, replica).Should().BeSameAs(newer);
        older.Ended.IsCancellationRequested.Should().BeTrue();
        cleanup.Calls.Should().ContainSingle().Which.Should().BeSameAs(older);
    }

    private static PooledBinding Make(PooledBindingKind kind, Guid subject, PoolReplicaId replica) =>
        new(kind, "fixture.plugin", subject, replica, Substitute.For<IPluginHostServices>());

    private sealed class EndedObserver(List<bool> seen) : IPooledBindingCleanup
    {
        public void Unbound(PooledBinding binding) => seen.Add(binding.Ended.IsCancellationRequested);
    }
}
