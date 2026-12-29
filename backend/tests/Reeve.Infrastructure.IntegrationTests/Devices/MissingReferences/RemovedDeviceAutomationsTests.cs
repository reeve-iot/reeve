using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Maintenance;
using NSubstitute;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.MissingReferences;

[Collection("InfrastructureIntegration")]
public sealed class RemovedDeviceAutomationsTests
{
    private static readonly DateTimeOffset Earlier = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = Earlier.AddHours(1);

    private readonly string _database = Guid.NewGuid().ToString("n");
    private readonly Guid _removedDevice = Guid.NewGuid();

    private sealed record Seeded(Guid Running, Guid ModelDisabled, Guid SwitchedOff, Guid AlreadyStopped, Guid Unaffected);

    [Fact]
    public async Task A_running_automation_on_a_removed_device_is_stopped()
    {
        var seeded = await SeedAsync();

        var stopped = await StopAsync();

        stopped.Should().ContainSingle(item => item.Id == seeded.Running);
        var row = await StoredAsync(seeded.Running);
        row.IsEnabled.Should().BeFalse();
        row.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
        row.DisabledDetail.Should().Be("Device 'Hall lamp' was removed.");
        row.UpdatedAtUtc.Should().Be(Now);
    }

    [Fact]
    public async Task An_automation_disabled_for_the_device_model_becomes_stopped_for_the_removed_device()
    {
        var seeded = await SeedAsync();

        var stopped = await StopAsync();

        stopped.Should().ContainSingle(item => item.Id == seeded.ModelDisabled);
        var row = await StoredAsync(seeded.ModelDisabled);
        row.IsEnabled.Should().BeFalse();
        row.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
        row.ModelDisabledAtUtc.Should().BeNull();
        row.ModelResumeEligible.Should().BeFalse();
    }

    [Fact]
    public async Task An_automation_switched_off_by_the_operator_is_left_alone()
    {
        var seeded = await SeedAsync();

        var stopped = await StopAsync();

        stopped.Select(item => item.Id).Should().NotContain(seeded.SwitchedOff);
        var row = await StoredAsync(seeded.SwitchedOff);
        row.IsEnabled.Should().BeFalse();
        row.DisabledReason.Should().BeNull();
        row.UpdatedAtUtc.Should().Be(Earlier);
    }

    [Fact]
    public async Task An_automation_already_stopped_for_a_removed_device_is_not_reported_again()
    {
        var seeded = await SeedAsync();

        var stopped = await StopAsync();

        stopped.Select(item => item.Id).Should().NotContain(seeded.AlreadyStopped);
        var row = await StoredAsync(seeded.AlreadyStopped);
        row.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
        row.DisabledDetail.Should().Be("Stopped before.");
        row.UpdatedAtUtc.Should().Be(Earlier);
    }

    [Fact]
    public async Task An_automation_that_uses_no_removed_device_keeps_running()
    {
        var seeded = await SeedAsync();

        var stopped = await StopAsync();

        stopped.Select(item => item.Id).Should().NotContain(seeded.Unaffected);
        var row = await StoredAsync(seeded.Unaffected);
        row.IsEnabled.Should().BeTrue();
        row.DisabledReason.Should().BeNull();
    }

    [Fact]
    public async Task A_second_stop_reports_nothing()
    {
        var seeded = await SeedAsync();
        var first = await StopAsync();

        var second = await StopAsync();

        first.Select(item => item.Id).Should().BeEquivalentTo([seeded.Running, seeded.ModelDisabled]);
        second.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_sees_a_device_go_stops_its_automation_under_the_friendly_name_and_asks_for_the_follow_ups()
    {
        var seeded = await SeedAsync();
        var maintenance = Substitute.For<IMaintenanceGrain>();
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.GetGrain<IMaintenanceGrain>(0).Returns(maintenance);
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(cluster)
            .AddSingleton<DeviceFollowUpsRequest>()
            .AddScoped(_ => TestDbContextFactory.Create(_database, ensureFresh: false))
            .AddScoped(provider => new RemovedDeviceAutomations(
                provider.GetRequiredService<ReeveDbContext>(), provider.GetRequiredService<ReeveDbContext>().WorkflowStore(),
                Substitute.For<IDeviceModelAlerts>(), new TestClock(Now)))
            .BuildServiceProvider();
        var present = DeviceState.Load([new DeviceRow(_removedDevice, "Hall lamp", "Light", null, [])]);
        var gone = DeviceState.Load([]);
        var first = RemovedDeviceReaction.Create(services);
        var second = RemovedDeviceReaction.Create(services);
        await first(present, CancellationToken.None);
        await second(present, CancellationToken.None);
        (await StoredAsync(seeded.Running)).IsEnabled.Should().BeTrue();

        await second(gone, CancellationToken.None);
        await first(gone, CancellationToken.None);

        var row = await StoredAsync(seeded.Running);
        row.DisabledReason.Should().Be(AutomationDisabledReasons.DeviceRemoved);
        row.DisabledDetail.Should().Be("Device 'Hall lamp' was removed.");
        await maintenance.Received(4).StartNowAsync(DeviceFollowUpsStep.Name);
    }

    private async Task<Seeded> SeedAsync()
    {
        await using var db = await TestDbContextFactory.CreateAsync(_database);
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Wf", null, "{}", null, null, true, userId, Earlier, null);
        await db.SeedWorkflowAsync(workflow);

        var onRemovedDevice = $$"""{"deviceId":"{{_removedDevice}}"}""";
        var running = Add(db, workflow.Id, userId, BuiltInTriggerTypes.StateChange, onRemovedDevice);
        var modelDisabled = Add(db, workflow.Id, userId, BuiltInTriggerTypes.StateChange, onRemovedDevice);
        modelDisabled.DisableForDeviceModel(Earlier);
        var switchedOff = Add(db, workflow.Id, userId, BuiltInTriggerTypes.StateChange, onRemovedDevice);
        switchedOff.SetEnabled(false, Earlier);
        var alreadyStopped = Add(db, workflow.Id, userId, BuiltInTriggerTypes.StateChange, onRemovedDevice);
        alreadyStopped.DisableForRemovedDevice(Earlier, "Stopped before.");
        var present = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, Guid.NewGuid(), "ext-present", "Desk lamp", "Light", null, DeviceAvailability.Online, Earlier);
        var unaffected = Add(db, workflow.Id, userId, BuiltInTriggerTypes.StateChange, $$"""{"deviceId":"{{present.Id}}"}""");
        await db.SaveChangesAsync();

        return new Seeded(running.Id, modelDisabled.Id, switchedOff.Id, alreadyStopped.Id, unaffected.Id);
    }

    private static Automation Add(ReeveDbContext db, Guid workflowId, Guid userId, string triggerType, string configuration)
    {
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflowId, null, true, false, userId, Earlier);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, triggerType, configuration, true, Earlier));
        return automation;
    }

    private async Task<IReadOnlyList<DisabledAutomation>> StopAsync()
    {
        await using var db = TestDbContextFactory.Create(_database, ensureFresh: false);
        var sut = new RemovedDeviceAutomations(db, db.WorkflowStore(), Substitute.For<IDeviceModelAlerts>(), new TestClock(Now));
        return await sut.StopAsync(new Dictionary<Guid, string> { [_removedDevice] = "Hall lamp" }, CancellationToken.None);
    }

    private async Task<Automation> StoredAsync(Guid automationId)
    {
        await using var db = TestDbContextFactory.Create(_database, ensureFresh: false);
        return await db.Automations.AsNoTracking().SingleAsync(item => item.Id == automationId);
    }
}
