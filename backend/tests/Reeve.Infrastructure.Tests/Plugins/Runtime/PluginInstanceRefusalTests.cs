using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginInstanceRefusalTests : IDisposable
{
    private const string TypeId = "acme.driver";

    private readonly Guid instanceId = Guid.NewGuid();
    private readonly PluginRuntimeRecords records = TestPluginRuntimeRecords.Create();
    private readonly IPooledInstances pooled = Substitute.For<IPooledInstances>();
    private readonly IPluginInstanceRowStore rows = Substitute.For<IPluginInstanceRowStore>();
    private readonly CancellationTokenSource stopping = new();

    public PluginInstanceRefusalTests() => Row(TypeId);

    public void Dispose() => stopping.Dispose();

    private void Row(string typeId, bool enabled = true) => StoredRow(new PluginInstanceRow(typeId, enabled, 1));

    private void StoredRow(PluginInstanceRow? row) =>
        rows.LoadForStartAsync(instanceId, Arg.Any<PluginConfig?>(), Arg.Any<CancellationToken>()).Returns(row);

    private PluginInstanceManager Manager(PluginRegistry? registry = null, IHostApplicationLifetime? lifetime = null) =>
        TestPluginInstanceManagers.Build(records, pooled, registry: registry, rows: rows, lifetime: lifetime);

    private IReadOnlyList<FaultOccurrences> Occurrences(string typeId = TypeId) => records.Occurrences.ForType(typeId);

    [Fact]
    public async Task A_start_whose_row_is_gone_is_not_started_and_records_nothing()
    {
        StoredRow(null);
        records.SetFinal(instanceId, TypeId, "3.0.0", InstanceStatus.Running);
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.NotStarted(NotStartedReason.RowGone));
        records.Get(instanceId).Should().BeNull("nothing may outlive an instance whose row is gone");
        Occurrences().Should().BeEmpty("a row that is gone is not a plugin fault");
        await manager.Invoking(m => m.StartInstanceAsync(instanceId, default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_start_whose_row_is_disabled_is_not_started_and_records_nothing()
    {
        Row(TypeId, enabled: false);
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.NotStarted(NotStartedReason.RowDisabled));
        records.Get(instanceId).Should().BeNull("a start that did not run records nothing");
        Occurrences().Should().BeEmpty("a row that says disabled is not a plugin fault");
        await manager.Invoking(m => m.StartInstanceAsync(instanceId, default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_reserved_type_id_faults_with_an_occurrence_at_no_version()
    {
        Row("types");
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.Failed("reserved_plugin_type_id", null));
        records.Get(instanceId).Should().Be(new InstanceRecord(instanceId, "types", null, InstanceStatus.Faulted));
        Occurrences("types").Should().ContainSingle().Which.Key.Version.Should().BeNull();
        await manager.Invoking(m => m.StartInstanceAsync(instanceId, default)).Should().NotThrowAsync();
    }

    [Fact]
    public async Task An_instanceless_type_is_not_applicable_and_leaves_no_record()
    {
        var changes = new List<string>();
        records.Changed += changes.Add;

        var result = await Manager(TestPluginInstanceManagers.EmptyRegistry(TypeId)).StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.NotApplicable());
        records.Get(instanceId).Should().BeNull();
        Occurrences().Should().BeEmpty();
        changes.Should().BeEmpty("no start is ever shown");
    }

    [Fact]
    public async Task A_type_that_is_not_loaded_fails_at_no_version()
    {
        var manager = Manager();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Version.Should().BeNull();
        records.Get(instanceId).Should().Be(new InstanceRecord(instanceId, TypeId, null, InstanceStatus.Faulted));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().BeNull();
        await manager.Invoking(m => m.StartInstanceAsync(instanceId, default))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*is not loaded*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_type_faults_at_its_version_and_asks_for_the_upgrade_only_when_one_cures_it(bool upgradeCures)
    {
        var registry = TestPluginInstanceManagers.EmptyRegistry();
        registry.Refuse(new NativePluginRefusal(TypeId, "2.7.4", "sdk_too_old", "The plugin needs a newer SDK.") { UpgradeHostCures = upgradeCures });
        var manager = Manager(registry);

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.Failed("The plugin needs a newer SDK.", "2.7.4") { UpgradeHostCures = upgradeCures });
        records.Get(instanceId).Should().Be(new InstanceRecord(instanceId, TypeId, "2.7.4", InstanceStatus.Faulted));
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().Be("2.7.4");
        (manager.GetHostUpgradeRequired(instanceId) is not null).Should().Be(upgradeCures);
        manager.IsInstanceRunning(instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task A_refusal_that_stands_already_is_recorded_once()
    {
        var manager = Manager();

        await manager.StartInstanceWithResultAsync(instanceId, default);
        await manager.StartInstanceWithResultAsync(instanceId, default);

        Occurrences().Should().ContainSingle().Which.Count.Should().Be(1);
    }

    [Fact]
    public async Task A_start_cancelled_before_it_begins_is_a_cancellation_and_writes_nothing()
    {
        var manager = Manager();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var result = await manager.StartInstanceWithResultAsync(instanceId, cancelled.Token);

        result.Should().Be(new CallResult.Cancelled());
        records.Get(instanceId).Should().BeNull();
        await manager.Invoking(m => m.StartInstanceAsync(instanceId, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_start_while_the_host_stops_is_refused_as_stopping_and_changes_nothing()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        var manager = Manager(lifetime: lifetime);
        await stopping.CancelAsync();

        var result = await manager.StartInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.Refused(RefusalKind.Stopping));
        records.Get(instanceId).Should().BeNull();
        Occurrences().Should().BeEmpty();
    }

    [Fact]
    public async Task Reloading_an_instance_no_pool_runs_answers_gone()
    {
        var manager = Manager();

        var result = await manager.ReloadPluginInstanceWithResultAsync(instanceId, default);

        result.Should().Be(new CallResult.Gone());
        await manager.Invoking(m => m.ReloadPluginInstanceAsync(instanceId, default)).Should().ThrowAsync<PluginInstanceNotRunningException>();
    }

    [Fact]
    public async Task Stopping_an_instance_that_was_never_refused_writes_no_record()
    {
        await Manager().StopInstanceAsync(instanceId, default);

        records.Get(instanceId).Should().BeNull();
    }

    [Fact]
    public async Task Stopping_a_refused_instance_ends_its_fault()
    {
        var manager = Manager();
        await manager.StartInstanceWithResultAsync(instanceId, default);

        await manager.StopInstanceAsync(instanceId, default);

        manager.GetHealth(instanceId).Status.Should().Be(PluginHealthStatus.Unknown);
        ((IPluginFaultSnapshot)manager).Faulted().Should().BeEmpty();
        records.Get(instanceId)!.Status.Should().Be(InstanceStatus.Stopped);
    }

    private static Task SettleAsync(PluginInstanceManager manager, params (Guid Id, bool Enabled)[] committed) =>
        ((IPluginInstanceRefusals)manager).SettleAsync(
            committed.ToDictionary(row => row.Id, row => new PluginInstanceRowState(TypeId, row.Enabled, 1, TypeId)), CancellationToken.None);

    [Fact]
    public async Task A_committed_enabled_instance_that_no_pool_can_run_stands_faulted()
    {
        var manager = Manager();

        await SettleAsync(manager, (instanceId, true));

        ((IPluginFaultSnapshot)manager).Faulted().Should().ContainSingle(fault => fault.InstanceId == instanceId)
            .Which.Message.Should().Contain("is not loaded");
    }

    [Fact]
    public async Task A_refused_instance_whose_type_comes_into_a_pool_stops_reading_faulted()
    {
        var manager = Manager();
        await SettleAsync(manager, (instanceId, true));
        pooled.Owns(instanceId).Returns(true);

        await SettleAsync(manager, (instanceId, true));

        ((IPluginFaultSnapshot)manager).Faulted().Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_instance_whose_row_is_disabled_stops_reading_faulted()
    {
        var manager = Manager();
        await SettleAsync(manager, (instanceId, true));

        await SettleAsync(manager, (instanceId, false));

        ((IPluginFaultSnapshot)manager).Faulted().Should().BeEmpty();
        records.Get(instanceId)!.Status.Should().Be(InstanceStatus.Stopped);
    }

    [Fact]
    public async Task A_refused_instance_whose_row_is_gone_is_forgotten()
    {
        var manager = Manager();
        await SettleAsync(manager, (instanceId, true));

        await SettleAsync(manager);

        ((IPluginFaultSnapshot)manager).Faulted().Should().BeEmpty();
        records.Get(instanceId).Should().BeNull();
    }
}
