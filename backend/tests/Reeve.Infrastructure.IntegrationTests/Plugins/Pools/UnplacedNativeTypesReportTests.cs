using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.ClusterCapture;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class UnplacedNativeTypesReportTests(ClusterCaptureWorld world) : IClassFixture<ClusterCaptureWorld>
{
    private static readonly DateTimeOffset Moment = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_report_names_every_offered_native_type_without_a_row_and_nothing_else()
    {
        var poolId = $"rep-{Guid.NewGuid():N}"[..20];
        var placed = $"placed-{Guid.NewGuid():N}"[..20];
        var waiting = $"waiting-{Guid.NewGuid():N}"[..20];
        var alsoWaiting = $"also-{Guid.NewGuid():N}"[..20];
        try
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginPools.Add(new PluginPool(poolId, "Report", "hash", Moment));
            db.PluginPoolAssignments.Add(new PluginPoolAssignment(placed, poolId, Moment));
            await db.SaveChangesAsync();

            var unplaced = await UnplacedNativeTypesReport.UnplacedAsync(db, [waiting, placed.ToUpperInvariant(), alsoWaiting], CancellationToken.None);

            unplaced.Should().Equal(new[] { alsoWaiting, waiting }.Order(StringComparer.Ordinal));
            (await UnplacedNativeTypesReport.UnplacedAsync(db, [placed], CancellationToken.None)).Should().BeEmpty();
        }
        finally
        {
            await using var scope = world.Scope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginPoolAssignments.RemoveRange(await db.PluginPoolAssignments.Where(row => row.PluginTypeId == placed).ToListAsync());
            db.PluginPools.RemoveRange(await db.PluginPools.Where(row => row.Id == poolId).ToListAsync());
            await db.SaveChangesAsync();
        }
    }
}
