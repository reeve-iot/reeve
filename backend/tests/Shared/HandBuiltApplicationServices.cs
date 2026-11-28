using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Tests.Shared;

internal static class HandBuiltApplicationServices
{
    public static DbContextOptions<WorkflowDbContext> WorkflowOptions { get; } =
        new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql("Host=unused").UseWorkflowPostgreSqlSchema().Options;

    private static readonly IServiceProvider Provider = new ServiceCollection().AddSingleton(WorkflowOptions).BuildServiceProvider();

    public static DbContextOptionsBuilder<ReeveDbContext> WithApplicationServices(this DbContextOptionsBuilder<ReeveDbContext> options) =>
        options.UseApplicationServiceProvider(Provider);
}
