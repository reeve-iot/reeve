using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class WorkflowBoundaryForeignKeyTests
{
    private const string ModelOnly = "Host=localhost;Database=model-only";

    private static IModel LibraryModel()
    {
        using var context = new WorkflowDbContext(new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql(ModelOnly)
            .UseWorkflowPostgreSqlSchema()
            .Options);
        return context.GetService<IDesignTimeModel>().Model;
    }

    private static IModel HostModel()
    {
        using var context = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(ModelOnly).Options);
        return context.GetService<IDesignTimeModel>().Model;
    }

    [Fact]
    public void Nothing_on_the_workflow_side_points_outward_any_more()
    {
        var own = WorkflowMappingDescription.Entities.ToHashSet(StringComparer.Ordinal);

        LibraryModel().GetEntityTypes()
            .Where(entity => own.Contains(entity.ClrType.Name))
            .SelectMany(entity => entity.GetForeignKeys()
                .Select(key => $"{entity.ClrType.Name} -> {key.PrincipalEntityType.ClrType.Name}"))
            .Where(line => !own.Contains(line.Split(" -> ")[1]))
            .Should().BeEmpty("a workflow table may not reference anything outside the library");
    }

    [Fact]
    public void Every_workflow_reference_column_exists()
    {
        ColumnExists("Workflow", "created_by_user_id").Should().BeTrue();
        ColumnExists("Workflow", "host_metadata").Should().BeTrue();
        ColumnExists("WorkflowVersion", "created_by_user_id").Should().BeTrue();
        ColumnExists("WorkflowDebugSession", "owner_user_id").Should().BeTrue();
        ColumnExists("WorkflowExecutionLog", "automation_id").Should().BeTrue();
        ColumnExists("WorkflowExecutionLog", "trigger_id").Should().BeTrue();
    }

    [Fact]
    public void Every_workflow_reference_column_is_indexed()
    {
        IndexedColumns("Workflow").Should().Contain("created_by_user_id");
        IndexedColumns("WorkflowVersion").Should().Contain("created_by_user_id");
        IndexedColumns("WorkflowDebugSession").Should().Contain("owner_user_id");
        IndexedColumns("WorkflowExecutionLog").Should().Contain("trigger_id");
        IndexedColumns("WorkflowExecutionLog").Should().Contain("automation_id");
    }

    [Fact]
    public void The_two_columns_that_still_bind_a_workflow_keep_their_index()
    {
        HostIndexedColumns("Automation").Should().Contain("WorkflowId");
        HostIndexedColumns("BlueprintInstallation").Should().Contain("WorkflowId");
    }

    [Fact]
    public void No_model_claims_the_two_inbound_constraints_any_more()
    {
        HostModel().GetEntityTypes()
            .SelectMany(entity => entity.GetForeignKeys())
            .Select(key => key.PrincipalEntityType.ClrType.Name)
            .Should().NotContain("Workflow");
    }

    [Fact]
    public void No_migration_takes_the_two_inbound_constraints_away()
    {
        var added = new List<string>();
        var removed = new List<string>();
        var tablesDropped = new List<string>();

        using var context = HostContext();
        var assembly = context.GetService<IMigrationsAssembly>();
        var provider = context.GetService<IDatabaseProvider>().Name;

        foreach (var entry in assembly.Migrations.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            foreach (var operation in assembly.CreateMigration(entry.Value, provider).UpOperations)
            {
                switch (operation)
                {
                    case AddForeignKeyOperation add when Inbound.Contains(add.Name, StringComparer.Ordinal):
                        added.Add(add.Name);
                        break;
                    case DropForeignKeyOperation drop when Inbound.Contains(drop.Name, StringComparer.Ordinal):
                        removed.Add(drop.Name);
                        break;
                    case DropTableOperation dropTable when dropTable.Name == "workflows":
                        tablesDropped.Add($"{entry.Key} drops {dropTable.Schema}.{dropTable.Name}");
                        break;
                }
            }
        }

        added.Should().Contain(Inbound, "both constraints must be created by some host migration");
        removed.Should().BeEmpty("these two are the database-level backstop under the delete guard");
        tablesDropped.Should().BeEmpty("dropping the principal table takes both constraints with it");
    }

    private static readonly string[] Inbound =
    [
        "FK_automations_workflows_WorkflowId",
        "FK_blueprint_installations_workflows_WorkflowId",
    ];

    private static readonly string MigrationsAssembly = typeof(ReeveDbContext).Assembly.FullName!;

    private static ReeveDbContext HostContext() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(ModelOnly, npgsql => npgsql.MigrationsAssembly(MigrationsAssembly)).Options);

    private static bool ColumnExists(string entityName, string columnName) =>
        LibraryModel().GetEntityTypes().Single(candidate => candidate.ClrType.Name == entityName)
            .GetProperties().Any(property => property.GetColumnName() == columnName);

    private static string[] IndexedColumns(string entityName) =>
        [.. LibraryModel().GetEntityTypes().Single(candidate => candidate.ClrType.Name == entityName)
            .GetIndexes().SelectMany(index => index.Properties).Cast<IReadOnlyProperty>().Select(property => property.GetColumnName())];

    private static string[] HostIndexedColumns(string entityName) =>
        [.. HostModel().GetEntityTypes().Single(candidate => candidate.ClrType.Name == entityName)
            .GetIndexes().SelectMany(index => index.Properties).Cast<IReadOnlyProperty>().Select(property => property.GetColumnName())];
}
