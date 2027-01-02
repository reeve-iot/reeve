using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Tests.Shared;

internal static class HandBuiltApplicationServices
{
    private static readonly IServiceProvider Provider =
        new ServiceCollection().AddSingleton(_ => WorkflowOptions!).BuildServiceProvider();

    public static DbContextOptions<WorkflowDbContext> WorkflowOptions { get; } =
        new DbContextOptionsBuilder<WorkflowDbContext>()
            .WithApplicationServices().UseNpgsql("Host=unused").UseWorkflowPostgreSqlSchema().Options;

    public static DbContextOptionsBuilder<TContext> WithApplicationServices<TContext>(this DbContextOptionsBuilder<TContext> options)
        where TContext : DbContext =>
        options.UseApplicationServiceProvider(Provider);
}
