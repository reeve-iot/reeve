using Reeve.Infrastructure.IntegrationTests.BusinessEvents;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.IntegrationTests.Locks;
using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Plugins;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Testing;
using Reeve.Tests.Shared;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelLockOrderTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset Now = new(2026, 10, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly CapabilityAvailabilityDescriptor Descriptor = new(DeviceType.Light,
        [new CapabilityAvailability("light.state", CapabilityKind.Toggle, false, "State")]);

    private readonly Guid userId = Guid.NewGuid();

    public enum Operator { RemoveSource, DetachSource, Merge, DeleteInstance }

    [Theory]
    [InlineData(Operator.RemoveSource)]
    [InlineData(Operator.DetachSource)]
    [InlineData(Operator.Merge)]
    [InlineData(Operator.DeleteInstance)]
    public async Task An_operator_change_waits_behind_a_plugin_removal_on_the_device_and_neither_deadlocks(Operator op)
    {
        var seed = await SeedAsync($"order-{op}", described: true);
        await PrepareAsync(op, seed);
        var parkAtSave = new ParkOnCommand(text => text.Contains("INSERT INTO core.device_model_events")
            || text.Contains("UPDATE core.logical_devices") || text.Contains("DELETE FROM core.device_sources"));
        await using var sinkHost = SinkHost.Create(seed.Connection, parkAtSave);
        var sink = sinkHost.SinkFor(seed.InstanceA);
        var operatorDb = Context(seed);

        var pluginRemoval = Attempt(() => sink.DeviceRemovedAsync("a-2", CancellationToken.None));
        await parkAtSave.Parked.WaitAsync(Bound);
        var operatorChange = Attempt(() => RunAsync(op, operatorDb, seed));
        await WaitUntilSomeoneWaitsOnALockAsync(seed.Connection);
        parkAtSave.Release();

        (await Task.WhenAll(pluginRemoval, operatorChange)).Should().NotBeEmpty().And.OnlyContain(error => error == null,
            "a lock-order cycle would have ended one side with a deadlock error");
        await using var check = Context(seed);
        (await SourcesOfAsync(check, seed.DeviceD)).Should().BeEquivalentTo(op switch
        {
            Operator.Merge => new[] { "b-1", "a-3", "b-x" },
            _ => ["a-3"],
        });
        (await check.DeviceModelEvents.AsNoTracking().Select(item => item.Origin + ":" + item.SourceId).ToListAsync())
            .Should().Contain($"source-removed:{seed.S2}");
    }

    [Theory]
    [InlineData(Operator.RemoveSource)]
    [InlineData(Operator.DetachSource)]
    [InlineData(Operator.Merge)]
    [InlineData(Operator.DeleteInstance)]
    public async Task An_operator_change_that_has_not_taken_its_locks_yet_does_not_deadlock_with_a_plugin_removal(Operator op)
    {
        var seed = await SeedAsync($"operator-first-{op}", described: true);
        await PrepareAsync(op, seed);
        using var parkAtGate = new AdvisoryLockWatch(_ => true);
        await using var operatorDb = Context(seed);
        var operatorChange = parkAtGate.RunAsync(() => RunAsync(op, operatorDb, seed));
        await parkAtGate.Parked.WaitAsync(Bound);

        await using var sinkHost = SinkHost.Create(seed.Connection, new ParkOnCommand(_ => false));
        var pluginRemoval = Attempt(() => sinkHost.SinkFor(seed.InstanceA).DeviceRemovedAsync("a-2", CancellationToken.None));
        await WaitUntilDoneOrBlockedAsync(seed.Connection, pluginRemoval);
        parkAtGate.Release();

        var errors = await Task.WhenAll(pluginRemoval, operatorChange);
        errors.Should().NotContain(error => IsDeadlock(error));
        errors.Should().NotBeEmpty().And.OnlyContain(error => error == null);
        await using var check = Context(seed);
        (await check.DeviceModelEvents.AsNoTracking().Select(item => item.Origin + ":" + item.SourceId).ToListAsync())
            .Should().Contain($"source-removed:{seed.S2}");
    }

    [Fact]
    public async Task A_plugin_removal_does_not_deadlock_with_an_operator_that_holds_the_gate_locks_and_wants_the_row()
    {
        var seed = await SeedAsync(nameof(A_plugin_removal_does_not_deadlock_with_an_operator_that_holds_the_gate_locks_and_wants_the_row), described: true);
        var parkAtRow = new ParkOnCommand(text => text.Contains("FOR UPDATE"));
        await using var operatorDb = Context(seed, parkAtRow);
        var operatorChange = RunAsync(Operator.RemoveSource, operatorDb, seed);
        await parkAtRow.Parked.WaitAsync(Bound);

        await using var sinkHost = SinkHost.Create(seed.Connection, new ParkOnCommand(_ => false));
        var pluginRemoval = Attempt(() => sinkHost.SinkFor(seed.InstanceA).DeviceRemovedAsync("a-2", CancellationToken.None));
        await WaitUntilDoneOrBlockedAsync(seed.Connection, pluginRemoval);
        parkAtRow.Release();

        var errors = await Task.WhenAll(pluginRemoval, operatorChange);
        errors.Should().NotContain(error => IsDeadlock(error));
        errors.Should().NotBeEmpty().And.OnlyContain(error => error == null);
        await using var check = Context(seed);
        (await SourcesOfAsync(check, seed.DeviceD)).Should().BeEquivalentTo(new[] { "a-3" });
    }

    [Fact]
    public async Task The_outage_record_of_an_instance_being_deleted_does_not_deadlock_with_the_delete()
    {
        var seed = await SeedAsync(nameof(The_outage_record_of_an_instance_being_deleted_does_not_deadlock_with_the_delete), described: true);
        await using (var setup = Context(seed))
        {
            (await setup.PluginInstances.SingleAsync(instance => instance.Id == seed.InstanceA)).SetEnabled(false, Now);
            await setup.SaveChangesAsync();
        }

        var parkAtDevices = new ParkOnCommand(text => text.Contains("UPDATE core.logical_devices"));
        await using var recorderDb = Context(seed, parkAtDevices);
        await using var deleteDb = Context(seed);

        var record = Attempt(() => Outage(recorderDb).RecordIfDisabledAsync(seed.InstanceA, CancellationToken.None));
        await parkAtDevices.Parked.WaitAsync(Bound);
        var delete = Attempt(() => PluginManagement(deleteDb).DeleteInstanceAsync(userId, seed.InstanceA, CancellationToken.None));
        await WaitUntilDoneOrBlockedAsync(seed.Connection, delete);
        parkAtDevices.Release();

        var errors = await Task.WhenAll(record, delete);
        errors.Where(IsDeadlock).Select(error => error!.ToString()).Should().BeEmpty();
        errors.Should().NotBeEmpty().And.OnlyContain(error => error == null);
        await using (var followerDb = Context(seed)) await RemoveDevicesOfAsync(followerDb, seed.InstanceA);
        await using var check = Context(seed);
        (await check.PluginInstances.AsNoTracking().AnyAsync(instance => instance.Id == seed.InstanceA)).Should().BeFalse();
        (await SourcesOfAsync(check, seed.DeviceD)).Should().Equal("b-1");
    }

    [Fact]
    public async Task A_health_write_does_not_deadlock_with_a_delete_that_renumbers_that_sources_priority()
    {
        var seed = await SeedAsync(nameof(A_health_write_does_not_deadlock_with_a_delete_that_renumbers_that_sources_priority), described: true);
        await DeleteRowAsync(seed, seed.InstanceB);
        var parkAtSave = new ParkOnCommand(text => text.Contains("DELETE FROM core.device_sources"));
        await using var deleteDb = Context(seed, parkAtSave);
        await using var healthDb = Context(seed);

        var delete = Attempt(() => RemoveDevicesOfAsync(deleteDb, seed.InstanceB));
        await parkAtSave.Parked.WaitAsync(Bound);
        var write = Attempt(() => Health(healthDb).RecordSourceHealthAsync(seed.DeviceD, seed.S3, ContractSourceHealth.Offline, Now.AddMinutes(1)));
        await WaitUntilSomeoneWaitsOnALockAsync(seed.Connection);
        parkAtSave.Release();

        var errors = await Task.WhenAll(delete, write);
        errors.Where(IsDeadlock).Select(error => error!.ToString()).Should().BeEmpty();
        errors.Should().NotBeEmpty().And.OnlyContain(error => error == null);
        await using var check = Context(seed);
        var written = await check.DeviceSources.AsNoTracking().SingleAsync(source => source.Id == seed.S3);
        written.Priority.Should().Be(1);
        written.Health.Should().Be(Reeve.Domain.Entities.SourceHealth.Offline);
    }

    [Fact]
    public async Task A_health_write_does_not_deadlock_with_a_re_home_that_renumbers_that_sources_priority()
    {
        var seed = await SeedAsync(nameof(A_health_write_does_not_deadlock_with_a_re_home_that_renumbers_that_sources_priority), described: true);
        var parkAtSave = new ParkOnCommand(text => text.Contains("INSERT INTO core.device_model_events"));
        await using var gateDb = Context(seed, parkAtSave);
        await using var healthDb = Context(seed);

        var rehome = Attempt(() => Gate(gateDb).Gate.ApplyAsync(seed.S2, ModelChangeOrigin.CapabilitiesChanged,
            Descriptor with { DeviceType = DeviceType.Switch }, CancellationToken.None));
        await parkAtSave.Parked.WaitAsync(Bound);
        var write = Attempt(() => Health(healthDb).RecordSourceHealthAsync(seed.DeviceD, seed.S3, ContractSourceHealth.Offline, Now.AddMinutes(1)));
        await WaitUntilSomeoneWaitsOnALockAsync(seed.Connection);
        parkAtSave.Release();

        var errors = await Task.WhenAll(rehome, write);
        errors.Where(IsDeadlock).Select(error => error!.ToString()).Should().BeEmpty();
        errors.Should().NotBeEmpty().And.OnlyContain(error => error == null);
        await using var check = Context(seed);
        (await SourcesOfAsync(check, seed.DeviceD)).Should().BeEquivalentTo(new[] { "b-1", "a-3" });
        (await check.DeviceSources.AsNoTracking().SingleAsync(source => source.Id == seed.S3)).Health
            .Should().Be(Reeve.Domain.Entities.SourceHealth.Offline);
    }

    [Fact]
    public async Task A_health_write_does_not_deadlock_with_a_deferred_collapse_that_renumbers_that_sources_priority()
    {
        var seed = await SeedAsync(nameof(A_health_write_does_not_deadlock_with_a_deferred_collapse_that_renumbers_that_sources_priority),
            described: true, otherPluginsSx: true);
        var parkAtSave = new ParkOnCommand(text => text.Contains("INSERT INTO core.device_model_events"));
        await using var gateDb = Context(seed, parkAtSave);
        await using var healthDb = Context(seed);

        var collapse = Attempt(() => Gate(gateDb).Gate.ApplyDeferredCollapseAsync(seed.Sx,
            new CollapseRequest(seed.InstanceA, "a-x", [], ["a-2"]), CancellationToken.None));
        await parkAtSave.Parked.WaitAsync(Bound);
        var write = Attempt(() => Health(healthDb).RecordSourceHealthAsync(seed.DeviceD, seed.S3, ContractSourceHealth.Offline, Now.AddMinutes(1)));
        await WaitUntilSomeoneWaitsOnALockAsync(seed.Connection);
        parkAtSave.Release();

        var errors = await Task.WhenAll(collapse, write);
        errors.Where(IsDeadlock).Select(error => error!.ToString()).Should().BeEmpty();
        errors.Should().NotBeEmpty().And.OnlyContain(error => error == null);
        await using var check = Context(seed);
        (await SourcesOfAsync(check, seed.DeviceD)).Should().BeEquivalentTo(new[] { "b-1", "a-3" });
        (await check.DeviceSources.AsNoTracking().SingleAsync(source => source.Id == seed.S3)).Health
            .Should().Be(Reeve.Domain.Entities.SourceHealth.Offline);
    }

    [Fact]
    public async Task Recording_the_stop_of_an_enabled_instance_takes_no_gate_locks()
    {
        var seed = await SeedAsync(nameof(Recording_the_stop_of_an_enabled_instance_takes_no_gate_locks), described: true);
        using var watch = new AdvisoryLockWatch();
        await using var db = Context(seed);

        await watch.RunAsync(() => Outage(db).RecordIfDisabledAsync(seed.InstanceA, CancellationToken.None));

        watch.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task An_outage_record_while_the_devices_of_a_deleted_instance_go_finds_nothing_and_reports_no_error()
    {
        var seed = await SeedAsync(nameof(An_outage_record_while_the_devices_of_a_deleted_instance_go_finds_nothing_and_reports_no_error), described: true);
        await DeleteRowAsync(seed, seed.InstanceA);
        var parkAtSave = new ParkOnCommand(text => text.Contains("DELETE FROM core.device_sources"));
        await using var deleteDb = Context(seed, parkAtSave);
        await using var recorderDb = Context(seed);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();

        var delete = Attempt(() => RemoveDevicesOfAsync(deleteDb, seed.InstanceA));
        await parkAtSave.Parked.WaitAsync(Bound);
        var record = Attempt(() => Outage(recorderDb, notifier).RecordIfDisabledAsync(seed.InstanceA, CancellationToken.None));
        await WaitUntilDoneOrBlockedAsync(seed.Connection, record);
        parkAtSave.Release();

        (await Task.WhenAll(delete, record)).Should().NotBeEmpty().And.OnlyContain(error => error == null);
        notifier.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_outage_record_that_waits_behind_a_merge_marks_the_source_on_the_device_that_now_owns_it()
    {
        var seed = await SeedAsync(nameof(An_outage_record_that_waits_behind_a_merge_marks_the_source_on_the_device_that_now_owns_it),
            described: true, deviceDSources: 1, otherPluginsSx: true);
        var parkAtSave = new ParkOnCommand(text => text.Contains("DELETE FROM core.logical_devices"));
        await using var mergeDb = Context(seed, parkAtSave);
        await using var recorderDb = Context(seed);

        var merge = Attempt(() => Logical(mergeDb).MergeAsync(seed.DeviceD, seed.DeviceX));
        await parkAtSave.Parked.WaitAsync(Bound);
        var record = Attempt(() => Outage(recorderDb).RecordAsync(seed.InstanceA, CancellationToken.None));
        await WaitUntilSomeoneWaitsOnALockAsync(seed.Connection);
        parkAtSave.Release();

        (await Task.WhenAll(merge, record)).Should().NotBeEmpty().And.OnlyContain(error => error == null);
        await using var after = Context(seed);
        var marked = await after.DeviceSources.AsNoTracking().Where(source => source.PluginInstanceId == seed.InstanceA)
            .Select(source => new { source.OfflineByHost, DeviceId = EF.Property<Guid>(source, "LogicalDeviceId") })
            .ToListAsync();
        marked.Should().NotBeEmpty().And.OnlyContain(source => source.OfflineByHost && source.DeviceId == seed.DeviceD);
    }

    private static PluginDeviceRuntimeService Health(ReeveDbContext db)
    {
        var clock = new TestClock(Now.AddMinutes(1));
        return new PluginDeviceRuntimeService(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock,
            Substitute.For<IDeviceRealtimeNotifier>(), NullLogger<PluginDeviceRuntimeService>.Instance,
            IngestViewCaching.Standalone(clock), new SettableConfigView<Reeve.Application.Alerts.OpenAlertState>());
    }

    private static PluginInstanceOutage Outage(ReeveDbContext db, IDeviceRealtimeNotifier? notifier = null)
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var (gate, _) = Gate(db);
        return new PluginInstanceOutage(db, gate, clock,
            notifier ?? Substitute.For<IDeviceRealtimeNotifier>(),
            new RecordingSourceSwitches(),
            NullLogger<PluginInstanceOutage>.Instance);
    }

    [Fact]
    public async Task A_return_waiting_behind_operator_removal_restarts_after_the_source_set_grows()
    {
        var seed = await SeedAsync(nameof(A_return_waiting_behind_operator_removal_restarts_after_the_source_set_grows), described: true);
        var retiredId = Guid.NewGuid();
        var source = new DeviceSource(seed.InstanceA, $"return-{seed.DbName}", "Light", null, Now);
        var retired = new LogicalDevice(retiredId, "Light", "Return", null, source, Now);
        var owner = LogicalDevice.RehomeSource(retired, source.Id, "Switch", null, Guid.NewGuid(), Now.AddTicks(1)).Target;
        await using (var setup = Context(seed))
        {
            setup.LogicalDevices.AddRange(retired, owner);
            setup.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Now, Now,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor with { DeviceType = DeviceType.Switch }, CapabilityDescriptorSerialization.Options)));
            await setup.SaveChangesAsync();
        }

        var parkGateAtRow = new ParkOnCommand(text => text.Contains("FOR UPDATE"));
        await using var gateDb = Context(seed, parkGateAtRow);
        var (gate, _) = Gate(gateDb);
        var returnTask = Attempt(async () =>
        {
            await gate.ApplyAsync(source.Id, ModelChangeOrigin.Discovery, Descriptor with { DeviceType = DeviceType.Light }, CancellationToken.None);
        });
        await parkGateAtRow.Parked.WaitAsync(Bound);

        using var removalLocks = new AdvisoryLockWatch();
        await using var removalDb = Context(seed);
        var removeTask = Attempt(() => removalLocks.RunAsync(() => Logical(removalDb).RemoveAsync(retiredId)));
        await WaitUntilSomeoneWaitsOnALockAsync(seed.Connection);
        parkGateAtRow.Release();
        var outcomes = await Task.WhenAll(returnTask, removeTask);

        outcomes.Should().NotBeEmpty().And.OnlyContain(error => error == null);
        removalLocks.Asked.Count.Should().BeGreaterThan(1, "the device acquired a source after the remover's pre-read");
        await using var verify = Context(seed);
        (await verify.DeviceSources.AsNoTracking().AnyAsync(row => row.Id == source.Id)).Should().BeFalse();
        (await verify.LogicalDevices.AsNoTracking().SingleAsync(row => row.Id == owner.Id)).IsRetired.Should().BeTrue();
    }

    [Fact]
    public async Task A_return_waits_for_sorted_retired_and_replacement_locks_without_a_cycle()
    {
        var seed = await SeedAsync(nameof(A_return_waits_for_sorted_retired_and_replacement_locks_without_a_cycle), described: true);
        var retiredId = Guid.NewGuid();
        var source = new DeviceSource(seed.InstanceA, $"return-lock-{seed.DbName}", "Light", null, Now);
        var retired = new LogicalDevice(retiredId, "Light", "Return", null, source, Now);
        var owner = LogicalDevice.RehomeSource(retired, source.Id, "Switch", null, Guid.NewGuid(), Now.AddTicks(1)).Target;
        await using (var setup = Context(seed))
        {
            setup.LogicalDevices.AddRange(retired, owner);
            setup.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Now, Now,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor with { DeviceType = DeviceType.Switch }, CapabilityDescriptorSerialization.Options)));
            await setup.SaveChangesAsync();
        }

        await using var holder = Context(seed);
        var (holderGate, _) = Gate(holder);
        await using var holderTransaction = await holder.Database.BeginTransactionAsync();
        var ids = new[] { retiredId, owner.Id }.Order().ToArray();
        await holderGate.LockForModelChangeAsync([], ids, CancellationToken.None);
        foreach (var id in ids)
            await holder.Database.ExecuteSqlAsync($"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {id} FOR UPDATE");

        await using var returnDb = Context(seed);
        var (returnGate, _) = Gate(returnDb);
        var returning = Attempt(async () =>
        {
            await returnGate.ApplyAsync(source.Id, ModelChangeOrigin.Discovery,
                Descriptor with { DeviceType = DeviceType.Light }, CancellationToken.None);
        });
        await WaitUntilSomeoneWaitsOnALockAsync(seed.Connection);
        await holderTransaction.CommitAsync();

        (await returning).Should().BeNull();
        await using var verify = Context(seed);
        (await verify.DeviceSources.AsNoTracking().Where(row => row.Id == source.Id)
            .Select(row => EF.Property<Guid>(row, "LogicalDeviceId")).SingleAsync()).Should().Be(retiredId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_return_takes_its_two_devices_in_ascending_order_so_a_holder_of_one_cannot_form_a_cycle(bool rowLocks)
    {
        var seed = await SeedAsync($"{nameof(A_return_takes_its_two_devices_in_ascending_order_so_a_holder_of_one_cannot_form_a_cycle)}{rowLocks}", described: true);
        var retiredId = Guid.NewGuid();
        var source = new DeviceSource(seed.InstanceA, $"return-order-{seed.DbName}", "Light", null, Now);
        var retired = new LogicalDevice(retiredId, "Light", "Return", null, source, Now);
        var owner = LogicalDevice.RehomeSource(retired, source.Id, "Switch", null, Guid.NewGuid(), Now.AddTicks(1)).Target;
        await using (var setup = Context(seed))
        {
            setup.LogicalDevices.AddRange(retired, owner);
            setup.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Now, Now,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor with { DeviceType = DeviceType.Switch }, CapabilityDescriptorSerialization.Options)));
            await setup.SaveChangesAsync();
        }
        var ids = new[] { retiredId, owner.Id }.Order().ToArray();

        await using var holder = Context(seed);
        var (holderGate, _) = Gate(holder);
        await using var holderTransaction = await holder.Database.BeginTransactionAsync();
        async Task HoldAsync(Guid id)
        {
            if (rowLocks)
                await holder.Database.ExecuteSqlAsync($"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {id} FOR UPDATE");
            else
                await holderGate.LockForModelChangeAsync([], [id], CancellationToken.None);
        }
        await HoldAsync(ids[0]);

        await using var returnDb = Context(seed);
        var (returnGate, _) = Gate(returnDb);
        var returning = Attempt(async () =>
        {
            await returnGate.ApplyAsync(source.Id, ModelChangeOrigin.Discovery,
                Descriptor with { DeviceType = DeviceType.Light }, CancellationToken.None);
        });
        await WaitUntilSomeoneWaitsOnALockAsync(seed.Connection);
        var holderError = await Attempt(() => HoldAsync(ids[1]));
        try { await holderTransaction.CommitAsync(); } catch (Exception) { }

        holderError.Should().BeNull();
        (await returning).Should().BeNull();
    }

    [Fact]
    public async Task Removing_the_devices_of_a_deleted_instance_gives_up_when_a_source_appeared_before_its_locks_and_finishes_when_told_again()
    {
        var seed = await SeedAsync(nameof(Removing_the_devices_of_a_deleted_instance_gives_up_when_a_source_appeared_before_its_locks_and_finishes_when_told_again), described: true);
        await DeleteRowAsync(seed, seed.InstanceB);
        using var parkDelete = new AdvisoryLockWatch(_ => true);
        await using var deleteDb = Context(seed);
        var deletion = Attempt(() => parkDelete.RunAsync(() => RemoveDevicesOfAsync(deleteDb, seed.InstanceB)));
        await parkDelete.Parked.WaitAsync(Bound);

        var added = await AddDeviceAsync(seed, seed.InstanceB, "b-y");
        await using (var mergeDb = Context(seed)) await Logical(mergeDb).MergeAsync(seed.DeviceD, added.DeviceId);
        using var parkGate = new AdvisoryLockWatch(_ => true, parkNth: 2);
        await using var gateDb = Context(seed);
        var apply = Attempt(() => parkGate.RunAsync(() => Gate(gateDb).Gate.ApplyAsync(added.SourceId, ModelChangeOrigin.CapabilitiesChanged, Descriptor, CancellationToken.None)));
        await parkGate.Parked.WaitAsync(Bound);

        parkDelete.Release();
        await WaitUntilDoneOrBlockedAsync(seed.Connection, deletion);
        parkGate.Release();

        var errors = await Task.WhenAll(deletion, apply);
        errors.Should().NotContain(error => IsDeadlock(error));
        errors[0].Should().BeOfType<InvalidOperationException>();
        errors[1].Should().BeNull();
        await using (var againDb = Context(seed)) await RemoveDevicesOfAsync(againDb, seed.InstanceB);
        await using var check = Context(seed);
        (await SourcesOfAsync(check, seed.DeviceD)).Should().BeEquivalentTo(new[] { "a-2", "a-3" });
        (await check.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == seed.DeviceX)).Should().BeFalse();
        (await check.PluginInstances.AsNoTracking().AnyAsync(instance => instance.Id == seed.InstanceB)).Should().BeFalse();
    }

    [Fact]
    public async Task A_merge_retries_when_a_source_appeared_on_the_merged_away_device_before_its_locks_and_a_gate_holds_that_sources_lock()
    {
        var seed = await SeedAsync(nameof(A_merge_retries_when_a_source_appeared_on_the_merged_away_device_before_its_locks_and_a_gate_holds_that_sources_lock), described: true);
        using var parkMerge = new AdvisoryLockWatch(_ => true);
        await using var mergeDb = Context(seed);
        var merge = Attempt(() => parkMerge.RunAsync(() => Logical(mergeDb).MergeAsync(seed.DeviceD, seed.DeviceX)));
        await parkMerge.Parked.WaitAsync(Bound);

        var added = await AddDeviceAsync(seed, seed.InstanceA, "a-y");
        await using (var otherMergeDb = Context(seed)) await Logical(otherMergeDb).MergeAsync(seed.DeviceX, added.DeviceId);
        using var parkGate = new AdvisoryLockWatch(_ => true, parkNth: 2);
        await using var gateDb = Context(seed);
        var apply = Attempt(() => parkGate.RunAsync(() => Gate(gateDb).Gate.ApplyAsync(added.SourceId, ModelChangeOrigin.CapabilitiesChanged, Descriptor, CancellationToken.None)));
        await parkGate.Parked.WaitAsync(Bound);

        parkMerge.Release();
        await WaitUntilSomeoneWaitsOnALockAsync(seed.Connection);
        parkGate.Release();

        var errors = await Task.WhenAll(merge, apply);
        errors.Should().NotContain(error => IsDeadlock(error));
        errors.Should().NotBeEmpty().And.OnlyContain(error => error == null);
        await using var check = Context(seed);
        (await SourcesOfAsync(check, seed.DeviceD)).Should().BeEquivalentTo(new[] { "b-1", "a-2", "a-3", "b-x", "a-y" });
    }

    [Fact]
    public async Task Deleting_an_instance_decides_on_the_sources_present_after_its_locks_when_a_merge_added_one()
    {
        var seed = await SeedAsync(nameof(Deleting_an_instance_decides_on_the_sources_present_after_its_locks_when_a_merge_added_one),
            described: true, deviceDSources: 1, otherPluginsSx: true);
        await DeleteRowAsync(seed, seed.InstanceB);
        using var parkBeforeLocks = new AdvisoryLockWatch(_ => true);
        var deleteDb = Context(seed);
        var deletion = Attempt(() => parkBeforeLocks.RunAsync(() => RemoveDevicesOfAsync(deleteDb, seed.InstanceB)));
        await parkBeforeLocks.Parked.WaitAsync(Bound);

        await using (var mergeDb = Context(seed)) await Logical(mergeDb).MergeAsync(seed.DeviceD, seed.DeviceX);
        parkBeforeLocks.Release();

        (await deletion).Should().BeNull();
        await using var check = Context(seed);
        (await SourcesOfAsync(check, seed.DeviceD)).Should().BeEquivalentTo(new[] { "a-x" },
            "the device keeps the merged-in source of the other plugin");
        (await check.DeviceModelEvents.AsNoTracking().Select(item => item.Origin + ":" + item.SourceId).ToListAsync())
            .Should().Contain($"source-removed:{seed.S1}");
        (await ModelChangeRows.OfAsync(check, seed.DeviceD)).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Deleting_an_instance_removes_the_device_when_a_peer_removed_the_other_plugins_source_first()
    {
        var seed = await SeedAsync(nameof(Deleting_an_instance_removes_the_device_when_a_peer_removed_the_other_plugins_source_first), described: true, deviceDSources: 2);
        await DeleteRowAsync(seed, seed.InstanceB);
        using var parkBeforeLocks = new AdvisoryLockWatch(_ => true);
        var deleteDb = Context(seed);
        var deletion = Attempt(() => parkBeforeLocks.RunAsync(() => RemoveDevicesOfAsync(deleteDb, seed.InstanceB)));
        await parkBeforeLocks.Parked.WaitAsync(Bound);

        await using (var peerDb = Context(seed)) await Logical(peerDb).RemoveSourceAsync(seed.S2);
        parkBeforeLocks.Release();

        (await deletion).Should().BeNull();
        await using var check = Context(seed);
        (await check.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == seed.DeviceD)).Should().BeFalse(
            "its last source went with the instance; a device with no source is not representable");
        (await check.DeviceSources.AsNoTracking().AnyAsync(source => source.PluginInstanceId == seed.InstanceB)).Should().BeFalse();
    }

    [Fact]
    public async Task Deleting_an_instance_leaves_no_source_row_of_its_own_while_the_device_keeps_the_other_plugins_sources()
    {
        var seed = await SeedAsync(nameof(Deleting_an_instance_leaves_no_source_row_of_its_own_while_the_device_keeps_the_other_plugins_sources), described: true);
        await DeleteRowAsync(seed, seed.InstanceB);
        await using (var db = Context(seed)) await RemoveDevicesOfAsync(db, seed.InstanceB);

        await using var check = Context(seed);
        (await check.DeviceSources.AsNoTracking().Where(source => source.PluginInstanceId == seed.InstanceB).CountAsync()).Should().Be(0);
        (await check.DeviceCurrentStates.AsNoTracking().AnyAsync(state => state.DeviceSourceId == seed.S1)).Should().BeFalse();
        (await SourcesOfAsync(check, seed.DeviceD)).Should().BeEquivalentTo(new[] { "a-2", "a-3" });
    }

    [Fact]
    public async Task A_plugin_removal_decides_on_the_sources_present_after_its_locks_when_an_operator_removed_the_other_one()
    {
        var seed = await SeedAsync(nameof(A_plugin_removal_decides_on_the_sources_present_after_its_locks_when_an_operator_removed_the_other_one), described: true, deviceDSources: 2);
        using var parkBeforeLocks = new AdvisoryLockWatch(_ => true);
        await using var sinkHost = SinkHost.Create(seed.Connection, new ParkOnCommand(_ => false));
        var pluginRemoval = Attempt(() => parkBeforeLocks.RunAsync(() => sinkHost.SinkFor(seed.InstanceA).DeviceRemovedAsync("a-2", CancellationToken.None)));
        await parkBeforeLocks.Parked.WaitAsync(Bound);

        await using (var operatorDb = Context(seed)) await Logical(operatorDb).RemoveSourceAsync(seed.S1);
        parkBeforeLocks.Release();

        (await pluginRemoval).Should().BeNull();
        await using var check = Context(seed);
        (await check.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == seed.DeviceD)).Should().BeFalse(
            "the plugin's source was the last one left, so the device goes with it");
        (await check.DeviceSources.AsNoTracking().AnyAsync(source => source.Id == seed.S2)).Should().BeFalse();
    }

    [Theory]
    [InlineData(Operator.RemoveSource)]
    [InlineData(Operator.DetachSource)]
    [InlineData(Operator.Merge)]
    [InlineData(Operator.DeleteInstance)]
    public async Task Each_operator_path_records_its_event_and_revalidation_job_with_the_change(Operator op)
    {
        var seed = await SeedAsync($"record-{op}", described: true);
        await PrepareAsync(op, seed);
        await using (var db = Context(seed)) (await RunAsync(op, db, seed)).Should().BeNull();

        await using var check = Context(seed);
        var expectedSource = op == Operator.Merge ? seed.Sx : seed.S1;
        var recorded = await check.DeviceModelEvents.AsNoTracking()
            .SingleAsync(item => item.DeviceId == seed.DeviceD && item.SourceId == expectedSource);
        recorded.Origin.Should().Be(op == Operator.Merge ? "source-attached" : "source-removed");
        (op == Operator.Merge ? recorded.NewDescriptor : recorded.OldDescriptor).Should().NotBeNull();
        (await ModelChangeRows.OfAsync(check, seed.DeviceD)).Should().Contain(change => change.Cause == new ModelChangeCause.Structural(recorded.Id));
    }

    [Fact]
    public async Task Merging_an_undescribed_source_records_no_event()
    {
        var seed = await SeedAsync(nameof(Merging_an_undescribed_source_records_no_event), described: false);
        await using (var db = Context(seed)) await Logical(db).MergeAsync(seed.DeviceD, seed.DeviceX);

        await using var check = Context(seed);
        (await SourcesOfAsync(check, seed.DeviceD)).Should().Contain("b-x");
        (await check.DeviceModelEvents.AsNoTracking().AnyAsync(item => item.Origin == "source-attached")).Should().BeFalse();
        (await ModelChangeRows.OfAsync(check, seed.DeviceD)).Should().BeEmpty();
    }

    [Fact]
    public async Task Removing_the_last_source_removes_the_device_and_records_no_event()
    {
        var seed = await SeedAsync(nameof(Removing_the_last_source_removes_the_device_and_records_no_event), described: true);
        await using (var db = Context(seed)) await Logical(db).RemoveSourceAsync(seed.Sx);

        await using var check = Context(seed);
        (await check.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == seed.DeviceX)).Should().BeFalse();
        (await check.DeviceModelEvents.AsNoTracking().AnyAsync(item => item.SourceId == seed.Sx)).Should().BeFalse();
        (await ModelChangeRows.OfAsync(check, seed.DeviceX)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(Operator.RemoveSource)]
    [InlineData(Operator.DetachSource)]
    [InlineData(Operator.Merge)]
    [InlineData(Operator.DeleteInstance)]
    public async Task A_change_whose_commit_fails_leaves_no_event_job_or_source_change(Operator op)
    {
        var seed = await SeedAsync($"rollback-{op}", described: true);
        await PrepareAsync(op, seed);
        await using (var db = Context(seed, new FailCommit())) (await RunAsync(op, db, seed)).Should().NotBeNull();

        await using var check = Context(seed);
        (await check.DeviceModelEvents.AsNoTracking().CountAsync()).Should().Be(0);
        (await check.DeviceModelJobs.AsNoTracking().CountAsync()).Should().Be(0);
        (await ModelChangeRows.OfAsync(check)).Should().BeEmpty();
        (await SourcesOfAsync(check, seed.DeviceD)).Should().BeEquivalentTo(new[] { "b-1", "a-2", "a-3" });
        (await check.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == seed.DeviceX)).Should().BeTrue();
    }

    private async Task PrepareAsync(Operator op, Seeded seed)
    {
        if (op == Operator.DeleteInstance) await DeleteRowAsync(seed, seed.InstanceB);
    }

    private async Task DeleteRowAsync(Seeded seed, Guid instanceId)
    {
        await using var db = Context(seed);
        await PluginManagement(db).DeleteInstanceAsync(userId, instanceId, CancellationToken.None);
    }

    private static Task RemoveDevicesOfAsync(ReeveDbContext db, Guid instanceId) =>
        TestEventDelivery.DeliverAsync(db,
            new RemovedPluginInstanceDevices(Gate(db).Gate, Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
                new RecordingSourceSwitches(), new TestClock(DateTimeOffset.UtcNow)),
            new PluginInstanceRemoved(instanceId));

    private async Task<Exception?> RunAsync(Operator op, ReeveDbContext db, Seeded seed)
    {
        try
        {
            switch (op)
            {
                case Operator.RemoveSource: await Logical(db).RemoveSourceAsync(seed.S1); break;
                case Operator.DetachSource: await Logical(db).DetachSourceAsync(seed.DeviceD, seed.S1); break;
                case Operator.Merge: await Logical(db).MergeAsync(seed.DeviceD, seed.DeviceX); break;
                default: await RemoveDevicesOfAsync(db, seed.InstanceB); break;
            }
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task<Exception?> Attempt(Func<Task> call)
    {
        try
        {
            await call();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task<List<string>> SourcesOfAsync(ReeveDbContext db, Guid deviceId) =>
        await db.DeviceSources.AsNoTracking()
            .Where(source => EF.Property<Guid>(source, "LogicalDeviceId") == deviceId)
            .Select(source => source.ExternalId).ToListAsync();

    private static bool IsDeadlock(Exception? error)
    {
        for (; error != null; error = error.InnerException)
            if (error is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected }) return true;
        return false;
    }

    private static async Task WaitUntilSomeoneWaitsOnALockAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Bound);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(timeout.Token);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
        while ((long)(await command.ExecuteScalarAsync(timeout.Token))! == 0)
            await Task.Delay(25, timeout.Token);
    }

    private static async Task WaitUntilDoneOrBlockedAsync(string connectionString, Task done)
    {
        using var stop = new CancellationTokenSource();
        var blocked = WaitUntilSomeoneWaitsOnALockAsync(connectionString, stop.Token);
        await Task.WhenAny(done, blocked).WaitAsync(Bound);
        await stop.CancelAsync();
        try
        {
            await blocked;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task<(Guid DeviceId, Guid SourceId)> AddDeviceAsync(Seeded seed, Guid instanceId, string externalId)
    {
        await using var db = Context(seed);
        var source = new DeviceSource(instanceId, externalId, "Light", null, Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", $"Device {externalId}", null, source, Now);
        db.LogicalDevices.Add(device);
        db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Now, Now,
            capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
        return (device.Id, source.Id);
    }

    private async Task<Seeded> SeedAsync(string name, bool described, int deviceDSources = 3, bool otherPluginsSx = false)
    {
        var dbName = $"{name}-{Guid.NewGuid():N}";
        await using var db = TestDbContextFactory.Create(dbName);
        await db.SeedUserAsync(userId);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        db.SeedPluginInstance(a);
        db.SeedPluginInstance(b);
        var seed = new Seeded(db.Database.GetConnectionString()!, dbName, a, b, Guid.NewGuid(), Guid.NewGuid());

        DeviceSource Source(Guid instance, string external) => new(instance, external, "Light", null, Now);
        var s1 = Source(b, "b-1");
        var s2 = Source(a, "a-2");
        var s3 = Source(a, "a-3");
        var sx = otherPluginsSx ? Source(a, "a-x") : Source(b, "b-x");
        var deviceD = new LogicalDevice(seed.DeviceD, "Light", "Device D", null, s1, Now);
        if (deviceDSources >= 2) deviceD.AttachSource(s2, Now);
        if (deviceDSources >= 3) deviceD.AttachSource(s3, Now);
        db.LogicalDevices.Add(deviceD);
        db.LogicalDevices.Add(new LogicalDevice(seed.DeviceX, "Light", "Device X", null, sx, Now));
        var attached = new[] { s1, s2, s3 }.Take(deviceDSources).Append(sx);
        foreach (var source in attached.Where(item => described || item.Id != sx.Id))
            db.DeviceCurrentStates.Add(new DeviceCurrentState(source.Id, null, Now, Now,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(Descriptor, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
        return seed with { S1 = s1.Id, S2 = s2.Id, S3 = s3.Id, Sx = sx.Id };
    }

    private static ReeveDbContext Context(Seeded seed, params IInterceptor[] interceptors) =>
        TestDbContextFactory.Create(seed.DbName, ensureFresh: false, interceptors: interceptors);

    private LogicalDeviceService Logical(ReeveDbContext db)
    {
        var currentUser = Substitute.For<ICurrentUserAccessor>();
        currentUser.UserId.Returns(userId);
        currentUser.Principal.Returns((ClaimsPrincipal?)null);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>())
            .Returns(call => Task.FromResult(new Reeve.Contracts.EffectiveDeviceAccessResponse((Guid)call[1], true, true, "RolePermissions", null)));
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { "devices.view", "devices.control", "devices.manage" }));
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var (gate, _) = Gate(db);
        return new LogicalDeviceService(db, gate, clock,
            NullLogger<LogicalDeviceService>.Instance, currentUser, authorization,
            NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.ISourceRemovalNotifier>(), new global::Reeve.Infrastructure.IntegrationTests.NoWorkflowDraftRewrites(), new FakeLiveDeviceStates(), new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(db));
    }

    private static PluginManagementService PluginManagement(ReeveDbContext db)
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var (gate, _) = Gate(db);
        return new PluginManagementService(
            db,
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), instancelessPluginTypeIds: null),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Plugins.Operations.IPluginOperations>(),
            Substitute.For<IAuditWriter>(),
            IntegrationSettingsStoreTestFactory.Create(db, TestDbContextFactory.DataProtectionProvider,
                NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            clock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            HostModuleStore.ConsentStore(db),
            HostModuleStore.InstanceRepository(db),
            HostModuleStore.Context(db),
            workloadLifecycle: null,
            replicaIdentity: Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null,
            workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(
                Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("lock-order-tests")), businessEvents: NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            pluginTypes: Substitute.For<IPluginTypeView>(),
            pluginHealthView: TestPluginHealth.Local(Substitute.For<IPluginInstanceManager>()),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
            flows: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Flows.IPluginFlows>(), oauthTokenStore: TestPluginSignIn.Tokens(), reauthAlert: TestPluginSignIn.Alert(), workloadWrites: new Reeve.Infrastructure.IntegrationTests.Workloads.UntransactedWorkloadWrites(), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());
    }

    private static (IDeviceModelGate Gate, IDeviceModelJobSignal Signal) Gate(ReeveDbContext db)
    {
        var signal = Substitute.For<IDeviceModelJobSignal>();
        return (GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal), signal);
    }

    private sealed record Seeded(string Connection, string DbName, Guid InstanceA, Guid InstanceB, Guid DeviceD, Guid DeviceX)
    {
        public Guid S1 { get; init; }
        public Guid S2 { get; init; }
        public Guid S3 { get; init; }
        public Guid Sx { get; init; }
    }

    private sealed class ParkOnCommand(Func<string, bool> matches, int nth = 1) : DbCommandInterceptor
    {
        private readonly TaskCompletionSource parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int seen;

        public Task Parked => parked.Task;

        public void Release() => released.TrySetResult();

        private async Task ParkAsync(DbCommand command)
        {
            if (!matches(command.CommandText) || Interlocked.Increment(ref seen) != nth) return;
            parked.TrySetResult();
            await released.Task.WaitAsync(Bound);
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await ParkAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await ParkAsync(command);
            return result;
        }
    }

    private sealed class FailCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("commit refused by the test");
    }

    private sealed class SinkHost : IAsyncDisposable
    {
        private readonly ServiceProvider provider;

        private SinkHost(ServiceProvider provider) => this.provider = provider;

        public static SinkHost Create(string connectionString, IInterceptor interceptor)
        {
            var clock = new TestClock(DateTimeOffset.UtcNow);
            var services = new ServiceCollection();
            Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
            services.AddLogging();
            services.AddIngestViewCaching();
            services.AddScoped(sp => new ReeveDbContext(TestContextOptions.Watched(connectionString, sp)
                .AddInterceptors(interceptor)
                .Options));
            services.AddSingleton<ISystemClock>(clock);
            services.AddSingleton<Reeve.Application.Devices.IDeviceRealtimeNotifier, Reeve.Infrastructure.Devices.NoOpDeviceRealtimeNotifier>();
            services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
            services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
            services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());
            services.AddSingleton(NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>());
            services.AddSingleton<TelemetryLastValues>();
            return new SinkHost(services.BuildServiceProvider());
        }

        public InfrastructureDeviceEventSink SinkFor(Guid instanceId) => new(instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            provider.GetRequiredService<ISystemClock>(),
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>(),
            pluginTypeId: null);

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
