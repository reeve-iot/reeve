using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Watching;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Configuration.Watching;

internal static class WatchedDbContext
{
    public static ReeveDbContext Create(string databaseName, IConfigChanges changes, bool ensureFresh = true) =>
        TestDbContextFactory.Create(databaseName, ensureFresh, ensureFresh, [InterceptorFor(changes)]);

    public static ConfigChangeInterceptor InterceptorFor(IConfigChanges changes) => new(() => changes, NullLogger<ConfigChangeInterceptor>.Instance);
}
