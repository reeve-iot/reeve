using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.ClusterCapture;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class PluginPoolDeleteTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly DateTimeOffset Moment = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_pool_holding_an_installed_type_is_not_deleted_and_the_refusal_names_the_type()
    {
        var poolId = NewPoolId();
        var typeId = $"held-{Guid.NewGuid():N}"[..20];
        try
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var pool = new PluginPool(poolId, "Held", "hash", Moment);
            pool.MakeDefault();
            db.PluginPools.Add(pool);
            db.PluginInstallations.Add(new PluginInstallation(world.GrantRepositoryId, typeId, "1.0.0", world.UserId, Moment));
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(typeId, poolId, Moment));
            await db.SaveChangesAsync();

            var delete = () => PoolServiceRig.Create(db, new FixedClock()).DeleteAsync(world.UserId, poolId);

            var refused = (await delete.Should().ThrowAsync<PluginPoolRefusedException>()).Which;
            refused.Code.Should().Be(PoolRequestRefusals.PoolHasTypesCode);
            refused.Message.Should().Contain(typeId).And.Contain("Move them to another pool");
            (await db.PluginPools.AsNoTracking().AnyAsync(row => row.Id == poolId)).Should().BeTrue();
        }
        finally
        {
            await CleanAsync(poolId, typeId);
        }
    }

    [Fact]
    public async Task A_row_of_a_type_that_is_not_installed_goes_with_the_pool_and_so_does_the_default_flag()
    {
        var poolId = NewPoolId();
        var typeId = $"gone-{Guid.NewGuid():N}"[..20];
        try
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var pool = new PluginPool(poolId, "Gone", "hash", Moment);
            pool.MakeDefault();
            db.PluginPools.Add(pool);
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(typeId, poolId, Moment));
            await db.SaveChangesAsync();

            await PoolServiceRig.Create(db, new FixedClock()).DeleteAsync(world.UserId, poolId);

            (await db.PluginPools.AsNoTracking().AnyAsync(row => row.Id == poolId)).Should().BeFalse();
            (await db.PluginPoolAssignments.AsNoTracking().AnyAsync(row => row.PluginTypeId == typeId)).Should().BeFalse();
            (await db.PluginPools.AsNoTracking().AnyAsync(row => row.IsDefault && row.Id == poolId)).Should().BeFalse();
        }
        finally
        {
            await CleanAsync(poolId, typeId);
        }
    }

    private async Task CleanAsync(string poolId, string typeId)
    {
        await using var scope = world.Scope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPoolAssignments.RemoveRange(await db.PluginPoolAssignments.Where(row => row.PluginTypeId == typeId).ToListAsync());
        db.PluginInstallations.RemoveRange(await db.PluginInstallations.Where(row => row.PluginTypeId == typeId).ToListAsync());
        db.PluginPools.RemoveRange(await db.PluginPools.Where(row => row.Id == poolId).ToListAsync());
        await db.SaveChangesAsync();
    }

    private static string NewPoolId() => $"del-{Guid.NewGuid():N}"[..20];

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => Moment;
    }
}
