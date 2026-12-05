using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginRuntimeRecordsTests
{
    private const string Type = "zwave";
    private readonly ReplicaProcessIdentity _process = new(ReplicaA());

    private readonly PluginRegistry _registry = new(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
    private readonly NativeBootLedger _ledger = new();
    private readonly StubLifetime _lifetime = new();

    private PluginRuntimeRecords NewRecords(ISafeModeState? safeMode = null)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
        return new PluginRuntimeRecords(
            _registry, _ledger, safeMode ?? new SafeModeState(false, null), ReplicaA(), _process, clock, _lifetime);
    }

    private Guid Incarnation => _process.Local.ProcessId;

    private static IReplicaIdentity ReplicaA()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-A");
        return identity;
    }

    private static IPluginFactory Factory(string id)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(id);
        return factory;
    }

    [Fact]
    public void Read_returns_booting_until_boot_has_finished()
    {
        var records = NewRecords();
        _registry.TryRegister(Factory(Type), PluginFactoryOrigin.HotNativeInstall, "2.0.0");

        records.Read(Type).State.Should().Be(ReplicaTypeState.Booting);

        records.MarkBootFinished();

        records.BootFinished.IsCompleted.Should().BeTrue();
        records.Read(Type).State.Should().Be(ReplicaTypeState.RegisteredAtNothingRunning);
    }

    [Fact]
    public void Read_combines_the_registry_version_the_instance_records_and_boot_only_parts()
    {
        var records = NewRecords();
        records.MarkBootFinished();
        _registry.TryRegister(Factory(Type), PluginFactoryOrigin.HotNativeInstall, "2.0.0");
        records.SetFinal(Guid.NewGuid(), Type, "2.0.0", InstanceStatus.Running);

        records.Read(Type).Should().Match<TypeRuntimeState>(s => s.State == ReplicaTypeState.LoadedAt && s.Version == "2.0.0");

        _ledger.RecordBootOnlyParts(Type, BootOnlyPartKinds.Triggers, "1.9.0");

        records.Read(Type).Should().Match<TypeRuntimeState>(
            s => s.State == ReplicaTypeState.LoadedAtNeedsRestart && s.Version == "2.0.0");
    }

    [Fact]
    public void Boot_only_parts_recorded_at_the_registered_version_after_boot_clear_the_restart()
    {
        var records = NewRecords();
        records.MarkBootFinished();
        _registry.TryRegister(Factory(Type), PluginFactoryOrigin.HotNativeInstall, "2.0.0");
        records.SetFinal(Guid.NewGuid(), Type, "2.0.0", InstanceStatus.Running);
        _ledger.RecordBootOnlyParts(Type, BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers, "1.9.0");

        _ledger.RecordPartsLoaded(Type, BootOnlyPartKinds.WorkflowBlocks, "2.0.0");

        records.Read(Type).State.Should().Be(ReplicaTypeState.LoadedAtNeedsRestart);

        _ledger.RecordPartsLoaded(Type, BootOnlyPartKinds.AlertSubscribers, "2.0.0");

        records.Read(Type).Should().Match<TypeRuntimeState>(s => s.State == ReplicaTypeState.LoadedAt && s.Version == "2.0.0");
    }

    [Fact]
    public void A_recorded_block_outcome_is_read_back_until_it_is_forgotten_and_each_change_is_announced()
    {
        var records = NewRecords();
        var changed = new List<string>();
        records.Changed += changed.Add;
        var outcome = BlockSwapOutcome.NotSwapped("2.0.0", "the reload of instance x did not succeed");

        records.RecordBlocks(Type, outcome);
        records.Read(Type).Blocks.Should().Be(outcome);

        records.ForgetPartSwaps(Type);
        records.ForgetPartSwaps(Type);

        records.Read(Type).Blocks.Should().BeNull();
        changed.Should().Equal(Type, Type);
    }

    [Fact]
    public void An_instance_of_another_type_does_not_count()
    {
        var records = NewRecords();
        records.MarkBootFinished();
        _registry.TryRegister(Factory(Type), PluginFactoryOrigin.HotNativeInstall, "2.0.0");

        records.SetFinal(Guid.NewGuid(), "matter", "1.0.0", InstanceStatus.Running);

        records.Read(Type).State.Should().Be(ReplicaTypeState.RegisteredAtNothingRunning);
    }

    [Fact]
    public void Every_write_names_its_type()
    {
        var records = NewRecords();
        var changed = new List<string>();
        records.Changed += changed.Add;
        var id = Guid.NewGuid();

        records.SetStarting(id, Type);
        records.SetStartingVersion(id, Type, "2.0.0");
        records.SetFinal(id, Type, "2.0.0", InstanceStatus.Running);
        records.RecordOccurrence(Type, new FaultSubject.Instance(id), "2.0.0", "boom");
        _registry.TryRegister(Factory("matter"), PluginFactoryOrigin.HotNativeInstall, "1.0.0");
        records.Remove(id);

        changed.Should().Equal(Type, Type, Type, Type, "matter", Type);
    }

    [Fact]
    public void A_removed_record_no_longer_counts_and_removing_an_unknown_one_says_nothing()
    {
        var records = NewRecords();
        var id = Guid.NewGuid();
        records.SetFinal(id, Type, "2.0.0", InstanceStatus.Running);
        var changed = new List<string>();
        records.Changed += changed.Add;

        records.Remove(id);
        records.Remove(Guid.NewGuid());

        records.Get(id).Should().BeNull();
        changed.Should().Equal(Type);
    }

    [Fact]
    public void Occurrences_carry_this_replica_and_this_process()
    {
        var records = NewRecords();

        var occurrence = records.RecordOccurrence(Type, new FaultSubject.Registration(Type), "2.0.0", "trap")!;

        occurrence.Key.Should().Be(new OccurrenceKey("replica-A", Incarnation, new FaultSubject.Registration(Type), "2.0.0"));
        records.Read(Type).Occurrences.Should().ContainSingle().Which.Should().Be(occurrence);
    }

    [Fact]
    public void ReadAll_covers_exactly_the_targetable_types()
    {
        var records = NewRecords();
        _registry.TryRegister(Factory("builtin"), PluginFactoryOrigin.HotNativeInstall, null);

        records.ReplaceTargetable(["zwave", "matter"]);

        records.ReadAll().Select(s => s.PluginTypeId).Should().Equal("matter", "zwave");
        records.IsTargetable("ZWAVE").Should().BeTrue();
        records.IsTargetable("builtin").Should().BeFalse();
    }

    [Theory]
    [InlineData(false, false, SafeModeCause.Off)]
    [InlineData(true, false, SafeModeCause.Manual)]
    [InlineData(true, true, SafeModeCause.AutoAfterBootFailures)]
    public void The_safe_mode_cause_rides_beside_every_state(bool active, bool autoEngaged, SafeModeCause expected)
    {
        var records = NewRecords(new SafeModeState(active, "why", autoEngaged));

        records.Read(Type).SafeMode.Should().Be(expected);
    }

    [Fact]
    public void From_stopping_on_records_do_not_change_and_no_occurrence_is_written()
    {
        var records = NewRecords();
        records.MarkBootFinished();
        _registry.TryRegister(Factory(Type), PluginFactoryOrigin.HotNativeInstall, "2.0.0");
        var id = Guid.NewGuid();
        records.SetFinal(id, Type, "2.0.0", InstanceStatus.Running);
        var changed = new List<string>();
        records.Changed += changed.Add;

        _lifetime.Stop();
        records.SetFinal(id, Type, "2.0.0", InstanceStatus.Stopped);
        records.Remove(id);
        records.RecordOccurrence(Type, new FaultSubject.Instance(id), "2.0.0", "disposed while stopping").Should().BeNull();

        records.IsStopping.Should().BeTrue();
        records.Read(Type).State.Should().Be(ReplicaTypeState.LoadedAt, "a stopping replica never announces nothing running");
        records.Read(Type).Occurrences.Should().BeEmpty();
        changed.Should().BeEmpty();
    }

    [Fact]
    public void A_type_with_instances_that_boot_found_without_a_factory_changed_kind_once()
    {
        _ledger.RecordNoFactory("trigger-now", "1.4.0");
        var records = NewRecords();

        records.ReplaceTargetable(["trigger-now"]);
        records.ReplaceTargetable(["trigger-now"]);

        var occurrence = records.Occurrences.ForType("trigger-now").Should().ContainSingle().Subject;
        occurrence.Key.Version.Should().Be("1.4.0");
        occurrence.LatestReason.Should().Be("kind changed");
        occurrence.Count.Should().Be(1);
    }

    [Fact]
    public void A_type_without_instances_that_boot_found_without_a_factory_is_out_of_scope()
    {
        _ledger.RecordNoFactory("trigger-only", "1.4.0");
        var records = NewRecords();

        records.ReplaceTargetable(["some-other-type"]);

        records.Occurrences.ForType("trigger-only").Should().BeEmpty();
    }

    [Fact]
    public void A_type_that_has_a_factory_again_by_the_time_instances_are_known_did_not_change_kind()
    {
        _ledger.RecordNoFactory("trigger-now", "1.4.0");
        var records = NewRecords();
        _registry.TryRegister(Factory("trigger-now"), PluginFactoryOrigin.HotNativeInstall, "1.5.0").Should().BeTrue();

        records.ReplaceTargetable(["trigger-now"]);

        records.Occurrences.ForType("trigger-now").Should().BeEmpty();
    }

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => _stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => Stop();

        public void Stop() => _stopping.Cancel();
    }
}
