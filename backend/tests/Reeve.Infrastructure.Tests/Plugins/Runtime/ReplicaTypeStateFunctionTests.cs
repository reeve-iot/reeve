using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class ReplicaTypeStateFunctionTests
{
    private const string Type = "zwave";

    private static InstanceRecord Instance(InstanceStatus status, string? version) =>
        new(Guid.NewGuid(), Type, version, status);

    private static RegisteredParts Parts(string? version) => RegisteredParts.At(PluginPartKinds.Registrations, version);

    private static TypeState Compute(
        bool bootFinished = true,
        bool hasFactory = true,
        string? factoryVersion = "2.0.0",
        RegisteredParts? registeredParts = null,
        params InstanceRecord[] instances) =>
        ReplicaTypeStateFunction.Compute(
            new TypeStateInput(bootFinished, hasFactory, factoryVersion, instances, registeredParts));

    [Fact]
    public void Before_boot_has_finished_the_type_is_booting_whatever_else_is_true() =>
        Compute(bootFinished: false, instances: Instance(InstanceStatus.Running, "2.0.0"))
            .Should().Be(new TypeState(ReplicaTypeState.Booting, null));

    [Fact]
    public void Without_a_factory_the_type_is_not_registered_even_with_a_starting_instance() =>
        Compute(hasFactory: false, factoryVersion: null, instances: Instance(InstanceStatus.Starting, null))
            .Should().Be(new TypeState(ReplicaTypeState.NotRegistered, null));

    [Fact]
    public void A_starting_instance_makes_the_type_starting_even_when_the_rest_disagree() =>
        Compute(instances: new[] { Instance(InstanceStatus.Starting, null), Instance(InstanceStatus.Running, "1.0.0") })
            .Should().Be(new TypeState(ReplicaTypeState.Starting, null));

    [Fact]
    public void A_running_instance_on_another_version_than_the_factory_is_mixed() =>
        Compute(instances: new[] { Instance(InstanceStatus.Running, "1.9.0"), Instance(InstanceStatus.Running, "1.9.0") })
            .Should().Be(new TypeState(ReplicaTypeState.Mixed, null));

    [Fact]
    public void One_running_instance_off_the_factory_version_among_others_on_it_is_mixed() =>
        Compute(instances: new[] { Instance(InstanceStatus.Running, "2.0.0"), Instance(InstanceStatus.Running, "1.9.0") })
            .State.Should().Be(ReplicaTypeState.Mixed);

    [Fact]
    public void Mixed_beats_needs_a_restart() =>
        Compute(registeredParts: Parts("1.0.0"), instances: Instance(InstanceStatus.Running, "1.9.0"))
            .State.Should().Be(ReplicaTypeState.Mixed);

    [Fact]
    public void A_running_instance_at_version_none_disagrees_with_a_versioned_factory() =>
        Compute(instances: Instance(InstanceStatus.Running, null)).State.Should().Be(ReplicaTypeState.Mixed);

    [Fact]
    public void With_no_running_instance_the_type_is_registered_at_the_factory_version() =>
        Compute(instances: new[] { Instance(InstanceStatus.Faulted, "1.9.0"), Instance(InstanceStatus.Stopped, "1.9.0") })
            .Should().Be(new TypeState(ReplicaTypeState.RegisteredAtNothingRunning, "2.0.0"));

    [Fact]
    public void Registered_at_nothing_running_beats_needs_a_restart() =>
        Compute(registeredParts: Parts("1.9.0"))
            .State.Should().Be(ReplicaTypeState.RegisteredAtNothingRunning);

    [Fact]
    public void Registered_parts_at_another_version_need_a_restart() =>
        Compute(registeredParts: Parts("1.9.0"), instances: Instance(InstanceStatus.Running, "2.0.0"))
            .Should().Be(new TypeState(ReplicaTypeState.LoadedAtNeedsRestart, "2.0.0"));

    [Fact]
    public void Registered_parts_at_no_version_need_a_restart_after_a_versioned_install() =>
        Compute(registeredParts: Parts(null), instances: Instance(InstanceStatus.Running, "2.0.0"))
            .Should().Be(new TypeState(ReplicaTypeState.LoadedAtNeedsRestart, "2.0.0"));

    [Fact]
    public void Registered_parts_at_the_same_version_are_loaded() =>
        Compute(registeredParts: Parts("2.0.0"), instances: Instance(InstanceStatus.Running, "2.0.0"))
            .Should().Be(new TypeState(ReplicaTypeState.LoadedAt, "2.0.0"));

    [Fact]
    public void Everything_running_at_the_factory_version_is_loaded_at_it_whatever_the_faulted_ones_ran() =>
        Compute(instances: new[] { Instance(InstanceStatus.Running, "2.0.0"), Instance(InstanceStatus.Faulted, "1.9.0") })
            .Should().Be(new TypeState(ReplicaTypeState.LoadedAt, "2.0.0"));

    [Fact]
    public void A_kind_recorded_at_the_factory_version_after_boot_leaves_the_kinds_still_behind_needing_a_restart() =>
        Compute(
                registeredParts: RegisteredParts.At(PluginPartKinds.WorkflowBlocks | PluginPartKinds.AlertSubscribers, "1.9.0")
                    .With(PluginPartKinds.WorkflowBlocks, "2.0.0"),
                instances: Instance(InstanceStatus.Running, "2.0.0"))
            .Should().Be(new TypeState(ReplicaTypeState.LoadedAtNeedsRestart, "2.0.0"));

    [Fact]
    public void Every_kind_recorded_at_the_factory_version_after_boot_is_loaded() =>
        Compute(
                registeredParts: RegisteredParts.At(PluginPartKinds.WorkflowBlocks | PluginPartKinds.AlertSubscribers, "1.9.0")
                    .With(PluginPartKinds.WorkflowBlocks | PluginPartKinds.AlertSubscribers, "2.0.0"),
                instances: Instance(InstanceStatus.Running, "2.0.0"))
            .Should().Be(new TypeState(ReplicaTypeState.LoadedAt, "2.0.0"));
}
