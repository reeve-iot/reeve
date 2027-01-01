using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Changes;

internal static class WatchedDbContext
{
    public static ReeveDbContext Create(string databaseName, IChangeChannel changes, bool ensureFresh = true) =>
        TestDbContextFactory.Create(databaseName, ensureFresh, ensureFresh, options: connection => TestContextOptions.Watched(connection, changes));
}
