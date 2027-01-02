using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class DemoContentAlertDeliveryTests : IAsyncLifetime
{
    private DeviceRemovedWorld world = null!;

    public async ValueTask InitializeAsync() => world = await DeviceRemovedWorld.StartAsync();

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task The_demo_content_raises_and_clears_the_alerts_its_own_writes_make_true()
    {
        await using var seed = world.Open();
        var (target, inventory, rooms) = await DemoContentBuilderTests.SeedInventoryAsync(seed);

        await BuildAsync(target, inventory, rooms);

        await world.AllDeliveredAsync();
        (await OpenKindsAsync()).Should().Contain(SunTriggerLocationAlert.Kind);

        var removed = Guid.NewGuid();
        var sceneId = await seed.Scenes.Where(scene => scene.Name == "Movie Night").Select(scene => scene.Id).SingleAsync();
        var actionId = await seed.SceneDeviceActions.Where(action => action.SceneId == sceneId).Select(action => action.Id).FirstAsync();
        await seed.SceneDeviceActions.Where(action => action.Id == actionId)
            .ExecuteUpdateAsync(set => set.SetProperty(action => action.LogicalDeviceId, removed));
        var dashboard = await seed.SharedDashboards.SingleAsync(item => item.Id == DemoContentIds.SecurityDashboard);
        dashboard.Update(dashboard.Name,
            $$$"""{"rootContainer":{"id":"r","widgets":[{"id":"w","type":"device","deviceId":"{{{removed}}}"}]}}""", DeviceRemovedWorld.Now);
        await seed.SaveChangesAsync();
        await RaiseMissingAsync(HomeObjectKind.Scene, sceneId);
        await RaiseMissingAsync(HomeObjectKind.Dashboard, DemoContentIds.SecurityDashboard);
        await world.AllDeliveredAsync();
        (await OpenKindsAsync()).Should().Contain(MissingReferenceNotes.SceneKind).And.Contain(MissingReferenceNotes.DashboardKind);

        await BuildAsync(target, inventory, rooms);

        await world.AllDeliveredAsync();
        (await OpenKindsAsync()).Should().NotContain(MissingReferenceNotes.SceneKind).And.NotContain(MissingReferenceNotes.DashboardKind);
    }

    private async Task BuildAsync(DemoContentTarget target, Dictionary<string, Guid> inventory, Dictionary<string, string> rooms)
    {
        await using var scope = world.Main.CreateAsyncScope();
        var builder = DemoContentBuilderTests.CreateBuilder(scope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
            events: scope.ServiceProvider.GetRequiredService<IBusinessEvents>());
        await builder.BuildAsync(target, inventory, rooms, CancellationToken.None);
    }

    private async Task RaiseMissingAsync(HomeObjectKind kind, Guid id)
    {
        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        scope.ServiceProvider.GetRequiredService<IBusinessEvents>().Raise(db, new MissingReferencesChanged(kind, [id]));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private async Task<IReadOnlyList<string>> OpenKindsAsync()
    {
        await using var db = world.Open();
        return await db.AlertRows.AsNoTracking().Where(row => row.Active).Select(row => row.Kind).ToListAsync();
    }
}
