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
    public void The_host_context_describes_none_of_the_eleven_tables()
    {
        var described = HostModel().GetEntityTypes()
            .Select(entity => entity.ClrType.Name)
            .Intersect(WorkflowMappingDescription.Entities, StringComparer.Ordinal)
            .ToArray();

        described.Should().BeEmpty("ReeveDbContext stopped mapping the workflow tables in 4.2.0");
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
    public void Only_the_library_context_may_emit_ddl_for_the_eleven_tables()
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
            "Workflow key (id)",
            "WorkflowDebugSession key (id)",
            "WorkflowDebugSnapshot key (id)",
            "WorkflowExecutionLog key (id)",
            "WorkflowExecutionLogEntry key (Id)",
            "WorkflowExecutionState key (execution_id)",
            "WorkflowExecutionStep key (StartedAt,Id)",
            "WorkflowRestartGeneration key (workflow_id)",
            "WorkflowRestartWaiter key (workflow_id,generation)",
            "WorkflowSuspension key (id)",
            "WorkflowVersion key (id)");
    }

    [Fact]
    public void Every_index_the_eleven_tables_have_stays()
    {
        WorkflowMappingDescription.DescribeIndexes(LibraryModelWithSchema()).Should().Equal(
            "Workflow index (created_by_user_id) unique=False filter=-",
            "Workflow index (current_version_id) unique=False filter=-",
            "Workflow index (draft_version_id) unique=False filter=-",
            "WorkflowDebugSession index (owner_user_id) unique=False filter=-",
            "WorkflowDebugSession index (workflow_execution_log_id) unique=False filter=-",
            "WorkflowDebugSession index (workflow_id) unique=False filter=-",
            "WorkflowDebugSnapshot index (debug_session_id) unique=False filter=-",
            "WorkflowExecutionLog index (automation_id,started_at_utc) unique=False filter=-",
            "WorkflowExecutionLog index (trigger_id) unique=False filter=-",
            "WorkflowExecutionLog index (workflow_id) unique=False filter=-",
            "WorkflowExecutionLog index (workflow_version_id) unique=False filter=-",
            "WorkflowExecutionLogEntry index (ExecutionLogId,Timestamp) unique=False filter=-",
            "WorkflowExecutionState index (status,wait_until_utc) unique=False filter=-",
            """WorkflowExecutionState index (wait_for_event_key) unique=False filter="wait_for_event_key" IS NOT NULL""",
            "WorkflowExecutionState index (workflow_id,started_at_utc,execution_id) unique=False filter=-",
            "WorkflowExecutionState index (workflow_id,status) unique=False filter=-",
            "WorkflowExecutionStep index (ExecutionLogId,SortOrder) unique=False filter=-",
            "WorkflowSuspension index (execution_log_id) unique=False filter=-",
            """WorkflowSuspension index (resolved_at_utc,id) unique=False filter="status" IN ('Resumed', 'TimedOut')""",
            "WorkflowSuspension index (status,timeout_at_utc) unique=False filter=-",
            """WorkflowSuspension index (suspended_at_utc,id) unique=False filter="status" = 'Suspended' AND "kind" IN (0, 1, 3, 4)""",
            "WorkflowSuspension index (workflow_id) unique=False filter=-",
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
