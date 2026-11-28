using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class ReconcileTestServices
{
    internal static ServiceProvider Create()
    {
        var services = new ServiceCollection();
        services.AddDbContextPool<ReeveReadDbContext>(options => options
            .UseNpgsql("Host=unused").UseTimescaleDb()
            .ReplaceService<IModelCacheKeyFactory, ReeveModelCacheKeyFactory>()
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));
        services.AddDbContextPool<WorkflowDbContext>(options => options.UseNpgsql("Host=unused").UseWorkflowPostgreSqlSchema());
        return services.BuildServiceProvider();
    }
}
