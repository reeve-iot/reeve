using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.RuntimeSettings;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Tests.Shared;
using Xunit;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceRemovedDeliveryTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private DeviceRemovedWorld world = null!;
    private Guid removedId;
    private Guid keptId;

    public enum Order
    {
        DevicesFirst,
        ExposureFirst,
    }

    public async ValueTask InitializeAsync()
    {
        world = await DeviceRemovedWorld.StartAsync();
        removedId = Guid.NewGuid();
        keptId = Guid.NewGuid();
        await using var db = world.Open();
        db.SeedPluginInstance(removedId);
        db.SeedPluginInstance(keptId);
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task The_other_domains_remove_what_belonged_to_the_instance_and_keep_what_another_one_feeds()
    {
        var owned = await SeedBelongingsAsync();

        await DeleteAsync();
        await world.AllDeliveredAsync();

        await NothingOfTheInstanceIsLeftAsync(owned);
        world.Switches.Announced.Should().Equal(owned.Shared);
    }

    [Theory]
    [InlineData(Order.DevicesFirst)]
    [InlineData(Order.ExposureFirst)]
    public async Task The_exposure_of_a_shared_device_goes_to_the_next_owner_in_either_order(Order order)
    {
        var owned = await SeedBelongingsAsync();
        await RemoveRowAsync();

        if (order == Order.DevicesFirst)
        {
            await FollowAsync<RemovedPluginInstanceDevices>();
            await FollowAsync<RemovedPluginInstanceExposure>();
        }
        else
        {
            await FollowAsync<RemovedPluginInstanceExposure>();
            await FollowAsync<RemovedPluginInstanceDevices>();
        }

        await FollowAsync<RemovedPluginInstanceSinks>();
        await NothingOfTheInstanceIsLeftAsync(owned);
    }

    [Fact]
    public async Task A_domain_that_fails_does_not_stop_the_others_and_is_told_again()
    {
        var owned = await SeedBelongingsAsync();
        world.Faults.FailReadsOf("device_cloud_exposure AS t");

        await DeleteAsync();
        await Spin.UntilAsync(async () => await ReceiptsAsync() is var done && done.Contains("devices") && done.Contains("alerts"), Generous);

        (await ReceiptsAsync()).Should().NotContain("exposure");
        world.Faults.FailReadsOf(null);
        await world.AllDeliveredAsync();
        await NothingOfTheInstanceIsLeftAsync(owned);
    }

    [Fact]
    public async Task Hearing_of_the_removal_twice_changes_nothing()
    {
        var owned = await SeedBelongingsAsync();
        await DeleteAsync();
        await world.AllDeliveredAsync();

        await RaiseAsync();
        await world.AllDeliveredAsync();

        await NothingOfTheInstanceIsLeftAsync(owned);
    }

    [Fact]
    public async Task A_report_of_the_removed_instance_creates_no_device()
    {
        await DeleteAsync();
        await world.AllDeliveredAsync();

        await FluentActions.Awaiting(() => ReportAsync()).Should().ThrowAsync<InvalidOperationException>();

        await using var db = world.Open();
        (await db.LogicalDevices.AnyAsync()).Should().BeFalse();
        (await db.DeviceSources.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_report_that_passed_its_check_before_the_instance_row_went_creates_no_device()
    {
        await using var deleting = world.Open();
        await using var transaction = await deleting.Database.BeginTransactionAsync();
        await deleting.PluginInstances.Where(instance => instance.Id == removedId).ExecuteDeleteAsync();

        var reporting = Task.Run(ReportAsync);
        await world.WaitsForALockOrEndedAsync(reporting);
        await transaction.CommitAsync();

        await FluentActions.Awaiting(() => reporting).Should().ThrowAsync<InvalidOperationException>();
        await using var db = world.Open();
        (await db.LogicalDevices.AnyAsync()).Should().BeFalse();
    }

    private sealed record Belongings(Guid Alone, Guid Shared);

    private async Task<Belongings> SeedBelongingsAsync()
    {
        var alone = await world.AddDeviceAsync(removedId);
        var shared = await world.AddDeviceAsync(removedId, keptId);
        await using var db = world.Open();
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(alone.Id, removedId, JsonDocumentOf(), DeviceRemovedWorld.Now));
        db.DeviceCloudExposures.Add(new DeviceCloudExposure(shared.Id, removedId, JsonDocumentOf(), DeviceRemovedWorld.Now));
        await db.SaveChangesAsync();
        var store = new RuntimeSettingsStore(db, new RuntimeSettingsEncryptor(TestDbContextFactory.DataProtectionProvider),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        await new AlertDeliverySettings(IssueSeverity.Warning, [keptId, removedId]).WriteAsync(store);
        return new Belongings(alone.Id, shared.Id);
    }

    private static System.Text.Json.JsonDocument JsonDocumentOf() =>
        System.Text.Json.JsonDocument.Parse("""{"isExposed":true,"zone":"hall"}""");

    private async Task NothingOfTheInstanceIsLeftAsync(Belongings owned)
    {
        await using var db = world.Open();
        (await db.PluginInstances.AnyAsync(instance => instance.Id == removedId)).Should().BeFalse();
        (await db.DeviceSources.AnyAsync(source => source.PluginInstanceId == removedId)).Should().BeFalse();
        (await db.LogicalDevices.AnyAsync(device => device.Id == owned.Alone)).Should().BeFalse();
        (await db.LogicalDevices.Include(device => device.Sources).SingleAsync(device => device.Id == owned.Shared))
            .Sources.Select(source => source.PluginInstanceId).Should().Equal(keptId);
        var exposure = await db.DeviceCloudExposures.AsNoTracking().SingleAsync();
        exposure.LogicalDeviceId.Should().Be(owned.Shared);
        exposure.PluginInstanceId.Should().Be(keptId);
        (await AlertDeliverySettings.ReadAsync(db)).SinkInstanceIds.Should().Equal(keptId);
    }

    private async Task DeleteAsync()
    {
        await using var scope = world.Main.CreateAsyncScope();
        await world.Plugins(scope.ServiceProvider).DeleteInstanceAsync(Guid.NewGuid(), removedId, CancellationToken.None);
    }

    private async Task RemoveRowAsync()
    {
        await using var db = world.Open();
        await db.PluginInstances.Where(instance => instance.Id == removedId).ExecuteDeleteAsync();
    }

    private async Task FollowAsync<TFollower>()
        where TFollower : class, IFollow<PluginInstanceRemoved>
    {
        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var follower = ActivatorUtilities.CreateInstance<TFollower>(scope.ServiceProvider);
        await TestEventDelivery.DeliverAsync(db, follower, new PluginInstanceRemoved(removedId));
    }

    private async Task RaiseAsync()
    {
        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        scope.ServiceProvider.GetRequiredService<IBusinessEvents>().Raise(db, new PluginInstanceRemoved(removedId));
        await db.SaveChangesAsync();
    }

    private async Task ReportAsync()
    {
        await using var scope = world.Main.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>().SyncDiscoveredDeviceAsync(
            new PluginDeviceRuntimeDiscoveryRequest(removedId, "late", "late", "Light", "Late", null),
            [], ContractSourceHealth.Online);
    }

    private async Task<List<string>> ReceiptsAsync()
    {
        await using var db = world.Open();
        return await db.Set<BusinessEventReceiptRow>().Select(receipt => receipt.Domain).ToListAsync();
    }
}
