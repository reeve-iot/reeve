using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.InMemory.Infrastructure.Internal;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Workloads.Testing;

internal static partial class WorkloadsTestContext
{
    static partial void TryBuildInMemory(ReeveDbContext dbContext, ref WorkloadsDbContext? context)
    {
        var inMemory = dbContext.GetService<IDbContextOptions>().FindExtension<InMemoryOptionsExtension>();
        if (inMemory is null)
        {
            return;
        }

        var builder = new DbContextOptionsBuilder<WorkloadsDbContext>();
        builder.UseInMemoryDatabase(inMemory.StoreName!);
        builder.AddInterceptors(InterceptorsOf(dbContext));
        context = new WorkloadsDbContext(builder.Options, new WorkloadsStoreOptions());
    }
}
