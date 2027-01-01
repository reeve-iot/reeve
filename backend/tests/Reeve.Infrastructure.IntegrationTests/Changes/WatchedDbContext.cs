using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Changes;

internal static class WatchedDbContext
{
    public static ReeveDbContext Create(string databaseName, IChangeChannel changes, bool ensureFresh = true) =>
        TestDbContextFactory.Create(databaseName, ensureFresh, ensureFresh, configure: options => options.Announcing(changes));

    public static TBuilder Announcing<TBuilder>(this TBuilder options, IChangeChannel changes)
        where TBuilder : DbContextOptionsBuilder =>
        options.AddChangeInterceptor(new ChangeInterceptor(() => changes, NullLogger<ChangeInterceptor>.Instance));
}
