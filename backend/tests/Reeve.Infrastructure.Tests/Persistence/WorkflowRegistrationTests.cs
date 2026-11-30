using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class WorkflowRegistrationTests
{
    private const string ConnectionString = "Host=localhost;Database=model-only";

    private static ServiceProvider Build(Action<IServiceCollection> register)
    {
        var services = new ServiceCollection();
        register(services);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void The_schema_written_after_the_registration_still_reaches_the_context()
    {
        using var provider = Build(services => services.AddWorkflows(workflows =>
            workflows.ConfigureDbContext(options => options.UseNpgsql(ConnectionString))).AddPostgreSqlSchema());

        using var scope = provider.CreateScope();
        var model = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>()
            .GetService<IDesignTimeModel>().Model;

        var step = model.GetEntityTypes().Single(entity => entity.ClrType.Name == "WorkflowExecutionStep");
        step.FindAnnotation("TimescaleDB:IsHypertable")!.Value.Should().Be(true);
        step.FindPrimaryKey()!.Properties.Select(property => property.Name).Should().Equal("StartedAt", "Id");
    }

    [Fact]
    public void Without_the_schema_the_same_registration_produces_a_plain_table()
    {
        using var provider = Build(services => services.AddWorkflows(workflows =>
            workflows.ConfigureDbContext(options => options.UseNpgsql(ConnectionString))));

        using var scope = provider.CreateScope();
        var model = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>()
            .GetService<IDesignTimeModel>().Model;

        model.GetEntityTypes().Single(entity => entity.ClrType.Name == "WorkflowExecutionStep")
            .FindAnnotation("TimescaleDB:IsHypertable").Should().BeNull();
    }

    [Fact]
    public void The_library_migrations_apply_through_their_own_history_table()
    {
        using var provider = Build(services => services.AddWorkflows(workflows =>
            workflows.ConfigureDbContext(options => options.UseNpgsql(ConnectionString))).AddPostgreSqlSchema());

        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var options = context.GetService<IDbContextOptions>();

        var relational = options.Extensions.OfType<RelationalOptionsExtension>().ToArray();
        relational.Should().ContainSingle();
        context.GetService<IMigrationsAssembly>().Migrations.Should().NotBeEmpty();
        relational[0].MigrationsHistoryTableName.Should().Be("__WorkflowMigrationsHistory");
        relational[0].MigrationsHistoryTableSchema.Should().Be("automation");
    }
}
