using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Cluster.Generations;

public sealed class ReconcileDbContextFactory(IOptions<ClusterOptions> options, IServiceProvider services)
{
    public ReeveDbContext Create(ReconcileContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var builder = new DbContextOptionsBuilder<ReeveReadDbContext>(
            services.GetRequiredService<DbContextOptions<ReeveReadDbContext>>());
        OnPassConnection(builder, context);
        var db = new ReeveReadDbContext(builder.Options);
        db.Database.UseTransaction(context.Transaction);
        return db;
    }

    public WorkflowDbContext CreateWorkflow(ReconcileContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var builder = new DbContextOptionsBuilder<WorkflowDbContext>(
            services.GetRequiredService<DbContextOptions<WorkflowDbContext>>())
            .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        OnPassConnection(builder, context);
        var db = new WorkflowDbContext(builder.Options);
        db.Database.UseTransaction(context.Transaction);
        return db;
    }

    private void OnPassConnection(DbContextOptionsBuilder builder, ReconcileContext context)
    {
        var timeout = options.Value.ReconcileTimeout
            ?? throw new InvalidOperationException("Cluster:ReconcileTimeout is not set.");
        builder.UseNpgsql(context.Connection, npgsql => npgsql.CommandTimeout((int)Math.Ceiling(timeout.TotalSeconds)));
    }
}
