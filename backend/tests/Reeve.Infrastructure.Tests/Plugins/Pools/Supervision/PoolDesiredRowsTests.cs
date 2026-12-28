using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolDesiredRowsTests
{
    [Fact]
    public async Task Only_the_instances_whose_delete_has_begun_are_read_as_deleting()
    {
        await using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var staying = new PluginInstance(Guid.NewGuid(), "acme-bridge", "Staying", true, DateTimeOffset.UnixEpoch);
        var leaving = new PluginInstance(Guid.NewGuid(), "acme-bridge", "Leaving", true, DateTimeOffset.UnixEpoch);
        db.PluginInstances.AddRange(staying, leaving);
        db.Entry(leaving).Property(row => row.DeletingSinceUtc).CurrentValue = DateTimeOffset.UnixEpoch;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var inputs = await PoolDesiredRows.ReadAsync(db, TestContext.Current.CancellationToken);

        inputs.Deleting.Should().BeEquivalentTo([leaving.Id]);
    }
}
