using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class WorkflowDbContextParityTests
{
    private static IModel HostModel()
    {
        using var context = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql("Host=localhost;Database=model-only").Options);
        return context.GetService<IDesignTimeModel>().Model;
    }

    private static IModel LibraryModel()
    {
        using var context = new WorkflowDbContext(new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql("Host=localhost;Database=model-only").Options);
        return context.GetService<IDesignTimeModel>().Model;
    }

    private static IModel LibraryModelWithSchema()
    {
        using var context = new WorkflowDbContext(new DbContextOptionsBuilder<WorkflowDbContext>()
            .UseNpgsql("Host=localhost;Database=model-only")
            .UseWorkflowPostgreSqlSchema()
            .Options);
        return context.GetService<IDesignTimeModel>().Model;
    }

    [Fact]
    public void The_host_context_describes_none_of_the_library_s_tables()
    {
        var described = HostModel().GetEntityTypes()
            .Select(entity => entity.ClrType.Name)
            .Intersect(WorkflowMappingDescription.Entities, StringComparer.Ordinal)
            .ToArray();

        described.Should().BeEmpty("ReeveDbContext maps none of the workflow tables");
    }

    [Fact]
    public void The_host_context_maps_no_table_in_the_workflow_library_s_own_set()
    {
        var libraryTables = LibraryModel().GetEntityTypes()
            .Select(entity => $"{entity.GetSchema()}.{entity.GetTableName()}")
            .ToHashSet(StringComparer.Ordinal);

        HostModel().GetEntityTypes()
            .Select(entity => $"{entity.GetSchema()}.{entity.GetTableName()}")
            .Where(libraryTables.Contains)
            .Should().BeEmpty("only the library's context may describe its own tables");
    }

    [Fact]
    public void Only_the_library_context_may_emit_ddl_for_the_library_s_tables()
    {
        var library = LibraryModel();

        foreach (var name in WorkflowMappingDescription.Entities)
        {
            library.GetEntityTypes().Single(entity => entity.ClrType.Name == name)
                .IsTableExcludedFromMigrations().Should().BeFalse($"the library owns the DDL for {name}");
        }
    }

    [Fact]
    public void The_library_model_carries_no_timescale_annotation_anywhere()
    {
        LibraryModel().GetEntityTypes()
            .SelectMany(entity => entity.GetAnnotations())
            .Select(annotation => annotation.Name)
            .Where(name => name.StartsWith("TimescaleDB:", StringComparison.Ordinal))
            .Should().BeEmpty();
    }

    [Fact]
    public void Every_table_keeps_the_key_it_has()
    {
        WorkflowMappingDescription.DescribeKeys(LibraryModelWithSchema()).Should().Equal(
            "MachineRunBudgetEntity key (workflow_id)",
            "MachineRunEntity key (execution_id)",
            "MachineRunPinEntity key (execution_id,workflow_id,version_id)",
            "MachineRunWaitEntity key (execution_id,wait_sequence,key)",
            "Workflow key (id)",
            "WorkflowCompilation key (workflow_version_id,definition_digest,dependency_hash)",
            "WorkflowExecutionLog key (id)",
            "WorkflowExecutionLogEntry key (Id)",
            "WorkflowExecutionStep key (StartedAt,Id)",
            "WorkflowVersion key (id)");
    }

    [Fact]
    public void Every_index_of_the_library_s_tables_stays()
    {
        WorkflowMappingDescription.DescribeIndexes(LibraryModelWithSchema()).Should().Equal(
            "MachineRunEntity index (admission_order) unique=True filter=-",
            "MachineRunEntity index (admitted_at,execution_id) unique=False filter=-",
            "MachineRunEntity index (finished_at) unique=False filter=state = 'Finished'",
            "MachineRunEntity index (workflow_id,admission_order) unique=False filter=state <> 'Finished'",
            "MachineRunEntity index (workflow_id,admitted_at,execution_id) unique=False filter=-",
            "MachineRunPinEntity index (version_id) unique=False filter=-",
            "MachineRunPinEntity index (workflow_id) unique=False filter=-",
            "MachineRunWaitEntity index (key) unique=False filter=-",
            "Workflow index (created_by_user_id) unique=False filter=-",
            "Workflow index (current_version_id) unique=False filter=-",
            "Workflow index (draft_version_id) unique=False filter=-",
            "WorkflowExecutionLog index (automation_id,started_at_utc) unique=False filter=-",
            "WorkflowExecutionLog index (trigger_id) unique=False filter=-",
            "WorkflowExecutionLog index (workflow_id) unique=False filter=-",
            "WorkflowExecutionLog index (workflow_version_id) unique=False filter=-",
            "WorkflowExecutionLogEntry index (ExecutionLogId,Timestamp) unique=False filter=-",
            "WorkflowExecutionStep index (ExecutionLogId,SortOrder) unique=False filter=-",
            "WorkflowVersion index (created_by_user_id) unique=False filter=-",
            "WorkflowVersion index (workflow_id,version_number) unique=True filter=-");
    }

    [Fact]
    public void The_add_on_changes_the_key_and_leaves_every_other_name_alone()
    {
        WorkflowMappingDescription.Describe(LibraryModelWithSchema())
            .Should().Equal(WorkflowMappingDescription.Describe(LibraryModel()));

        WorkflowMappingDescription.DescribeIndexes(LibraryModelWithSchema())
            .Should().Equal(WorkflowMappingDescription.DescribeIndexes(LibraryModel()));
    }
}
