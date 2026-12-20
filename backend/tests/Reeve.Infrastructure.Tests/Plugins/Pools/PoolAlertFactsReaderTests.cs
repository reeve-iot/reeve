using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolAlertFactsReaderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private readonly string databaseName = $"pool-facts-{Guid.NewGuid():N}";
    private readonly ServiceProvider services;

    public PoolAlertFactsReaderTests()
    {
        services = new ServiceCollection()
            .AddScoped(_ => new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options))
            .BuildServiceProvider();
    }

    public void Dispose() => services.Dispose();

    [Fact]
    public async Task The_pools_are_the_rows_with_their_required_count_in_the_order_of_their_ids()
    {
        await SeedAsync(
            new PluginPool("quiet", "Quiet", "hash", Now.AddDays(-1), requiredProcesses: 0),
            new PluginPool("busy", "Busy", "hash", Now.AddDays(-2), requiredProcesses: 1));

        var facts = await new PoolAlertFactsReader(services.GetRequiredService<IServiceScopeFactory>()).ReadAsync(CancellationToken.None);

        facts.ConnectingPools.Select(pool => (pool.PoolId, pool.RequiredProcesses)).Should().Equal(("busy", 1), ("quiet", 0));
    }

    [Fact]
    public async Task Without_rows_there_are_no_pools()
    {
        var facts = await new PoolAlertFactsReader(services.GetRequiredService<IServiceScopeFactory>()).ReadAsync(CancellationToken.None);

        facts.ConnectingPools.Should().BeEmpty();
    }

    private async Task SeedAsync(params PluginPool[] pools)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginPools.AddRange(pools);
        await db.SaveChangesAsync();
    }
}
