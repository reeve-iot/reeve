using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class StuckCollapseDeliveryTests : IAsyncLifetime
{
    private const string Kind = "plugin.issue";

    private DeviceRemovedWorld world = null!;

    public enum Loss
    {
        DeviceDeleted,
        SourceDeleted,
        SourceReportedGone,
        PluginInstanceDeleted,
    }

    private sealed record Stuck(LogicalDevice Target, LogicalDevice Replaced, DeviceSource Source, Guid JobSourceId, DeviceModelJob Job);

    public async ValueTask InitializeAsync() => world = await DeviceRemovedWorld.StartAsync();

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Theory]
    [InlineData(Loss.DeviceDeleted)]
    [InlineData(Loss.SourceDeleted)]
    [InlineData(Loss.SourceReportedGone)]
    [InlineData(Loss.PluginInstanceDeleted)]
    public async Task A_stuck_collapse_whose_reporting_source_is_lost_clears_its_alert(Loss loss)
    {
        var instanceId = Guid.NewGuid();
        var otherInstanceId = Guid.NewGuid();
        var stuck = await ArrangeAsync(instanceId, loss == Loss.PluginInstanceDeleted ? otherInstanceId : instanceId);
        await OpenAlertAsync(stuck.Job);

        await using (var scope = world.Main.CreateAsyncScope())
        {
            var reporting = stuck.Target.Sources.Single(source => source.Id == stuck.JobSourceId);
            switch (loss)
            {
                case Loss.DeviceDeleted:
                    await world.LogicalDevices(scope.ServiceProvider).RemoveAsync(stuck.Target.Id);
                    break;
                case Loss.SourceDeleted:
                    await world.LogicalDevices(scope.ServiceProvider).RemoveSourceAsync(reporting.Id);
                    break;
                case Loss.SourceReportedGone:
                    await world.Sink(reporting.PluginInstanceId).DeviceRemovedAsync(reporting.ExternalId, CancellationToken.None);
                    break;
                case Loss.PluginInstanceDeleted:
                    await world.Plugins(scope.ServiceProvider)
                        .DeleteInstanceAsync(Guid.NewGuid(), reporting.PluginInstanceId, CancellationToken.None);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(loss), loss, null);
            }
        }

        await world.Changes.NextAsync();
        await world.AllDeliveredAsync();
        (await OpenAlertsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_detached_source_takes_the_new_device_name_into_the_stuck_collapse_alert()
    {
        var instanceId = Guid.NewGuid();
        var stuck = await ArrangeAsync(instanceId, instanceId);
        await OpenAlertAsync(stuck.Job);
        var before = (await OpenAlertsAsync()).Single();

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).DetachSourceAsync(stuck.Target.Id, stuck.JobSourceId);
        }

        await world.Changes.NextAsync();
        (await OpenAlertsAsync()).Single().Should().NotBe(before);
    }

    [Fact]
    public async Task A_plugin_report_that_renames_a_source_reaches_the_stuck_collapse_alert()
    {
        var instanceId = Guid.NewGuid();
        var stuck = await ArrangeAsync(instanceId, instanceId);
        await using (var db = world.Open())
        {
            var device = await db.LogicalDevices.SingleAsync(item => item.Id == stuck.Replaced.Id);
            device.Rename("Corner plug", DeviceRemovedWorld.Now);
            await db.SaveChangesAsync();
        }

        await OpenAlertAsync(stuck.Job);

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>().SyncDiscoveredDeviceAsync(
                new PluginDeviceRuntimeDiscoveryRequest(instanceId, stuck.Source.ExternalId, stuck.Source.ExternalId, "Light", "Old plug", "1.0.0"),
                [], Reeve.Contracts.Devices.SourceHealth.Online);
        }

        await world.Changes.NextAsync();
        (await OpenAlertsAsync()).Should().ContainSingle().Which.Should().Contain("'Old plug'");
    }

    [Fact]
    public async Task A_claim_of_a_collapse_whose_fifth_run_never_finished_raises_the_alert()
    {
        var stuck = await ArrangeAsync(Guid.NewGuid(), Guid.NewGuid(), DeviceModelJobStates.Running, attempts: 5);

        var claimed = await ClaimAsync();

        claimed!.Attempts.Should().Be(6);
        await world.Changes.NextAsync();
        (await OpenAlertsAsync()).Should().ContainSingle().Which.Should().Contain(CollapseStuckAlerts.Interrupted);
        await using var db = world.Open();
        (await db.DeviceModelJobs.AsNoTracking().SingleAsync(job => job.Id == stuck.Job.Id)).ResultReason
            .Should().Be(CollapseStuckAlerts.Interrupted);
    }

    [Theory]
    [InlineData(DeviceModelJobStates.Running, 4, CollapseStuckAlerts.Interrupted)]
    [InlineData(DeviceModelJobStates.Queued, 5, null)]
    public async Task A_claim_that_finds_no_fifth_unfinished_run_tells_nobody(string state, int attempts, string? reason)
    {
        await ArrangeAsync(Guid.NewGuid(), Guid.NewGuid(), state, attempts);

        var claimed = await ClaimAsync();

        claimed!.ResultReason.Should().Be(reason);
        (await world.WaitingEventsAsync()).Should().Be(0);
        (await OpenAlertsAsync()).Should().BeEmpty();
    }

    private async Task<DeviceModelJob?> ClaimAsync()
    {
        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var store = new EfDeviceModelJobStore(db, Substitute.For<IDeviceModelJobSignal>(), TimeProvider.System);
        return await scope.ServiceProvider.GetRequiredService<ICollapseStuckAlerts>().ClaimAsync(
            () => store.TryClaimAsync([DeviceModelJobKinds.Collapse], CancellationToken.None), CancellationToken.None);
    }

    private async Task<Stuck> ArrangeAsync(Guid instanceId, Guid reportingInstanceId,
        string state = DeviceModelJobStates.Queued, int attempts = 5)
    {
        var target = await world.AddDeviceAsync(instanceId, reportingInstanceId);
        var replaced = await world.AddDeviceAsync(instanceId);
        var reporting = target.Sources.OrderBy(source => source.Priority).Last();
        var successor = target.Sources.OrderBy(source => source.Priority).First();
        var source = replaced.Sources.Single();
        var request = new CollapseRequest(instanceId, successor.ExternalId,
            [new CollapseReplacement(source.ExternalId, null, null, successor.ExternalId, 1)], []);
        var job = new DeviceModelJob(Guid.NewGuid(), DeviceModelJobKinds.Collapse, reporting.Id, target.Id,
            CollapseWithRehome.WriteRequest(request), null, null, null, DeviceRemovedWorld.Now);
        Set(job, nameof(DeviceModelJob.Attempts), attempts);
        Set(job, nameof(DeviceModelJob.State), state);
        await using var db = world.Open();
        db.DeviceModelJobs.Add(job);
        await db.SaveChangesAsync();
        return new Stuck(target, replaced, source, reporting.Id, job);
    }

    private static void Set(DeviceModelJob job, string property, object value) =>
        typeof(DeviceModelJob).GetProperty(property)!.SetValue(job, value);

    private async Task OpenAlertAsync(DeviceModelJob job)
    {
        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        scope.ServiceProvider.GetRequiredService<IBusinessEvents>().Raise(db, new CollapseJobChanged(job.Id, "sources changed"));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        await world.Changes.NextAsync();
        await world.AllDeliveredAsync();
    }

    private async Task<IReadOnlyList<string>> OpenAlertsAsync()
    {
        await using var db = world.Open();
        return await db.AlertRows.AsNoTracking().Where(row => row.Kind == Kind && row.Active)
            .Select(row => row.Message).ToListAsync();
    }
}
