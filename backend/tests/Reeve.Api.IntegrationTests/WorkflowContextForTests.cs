using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Api.IntegrationTests;

internal static class WorkflowContextForTests
{
    private static readonly ConditionalWeakTable<ReeveDbContext, Companion> Companions = new();

    private sealed record Companion(DbContextId Lease, WorkflowDbContext Context);

    internal static WorkflowDbContext WorkflowStore(this ReeveDbContext host)
    {
        if (Companions.TryGetValue(host, out var existing))
        {
            if (existing.Lease == host.ContextId)
                return existing.Context;

            existing.Context.Dispose();
            Companions.Remove(host);
        }

        var companion = Over(host.Database.GetConnectionString()!);
        Companions.Add(host, new Companion(host.ContextId, companion));
        return companion;
    }

    internal static WorkflowDbContext Over(string connectionString) =>
        new(new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(connectionString)
            .UseWorkflowPostgreSqlSchema()
            .Options);

    internal static async Task SaveBothAsync(this ReeveDbContext host)
    {
        await host.WorkflowStore().SaveChangesAsync();
        await host.SaveChangesAsync();
    }

    internal static void SaveBoth(this ReeveDbContext host)
    {
        host.WorkflowStore().SaveChanges();
        host.SaveChanges();
    }
}
