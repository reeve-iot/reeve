using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Reeve.Infrastructure.Persistence;

internal sealed class ReeveModelCacheKeyFactory : IModelCacheKeyFactory
{
    public object Create(DbContext context, bool designTime) =>
        context is ReeveDbContext
            ? (typeof(ReeveDbContext), designTime)
            : (context.GetType(), designTime);
}
