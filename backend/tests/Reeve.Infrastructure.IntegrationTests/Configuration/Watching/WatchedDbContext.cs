using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Configuration.Watching;

internal static class WatchedDbContext
{
    public static ReeveDbContext Create(string databaseName, IConfigChanges changes, bool ensureFresh = true) =>
        TestDbContextFactory.Create(databaseName, ensureFresh, ensureFresh, configure: options => options.Announcing(changes));

    public static TBuilder Announcing<TBuilder>(this TBuilder options, IConfigChanges changes)
        where TBuilder : DbContextOptionsBuilder =>
        options.AddConfigChangeInterceptor(new ConfigChangeInterceptor(() => changes, NullLogger<ConfigChangeInterceptor>.Instance));
}
